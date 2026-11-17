using System.Text;
using ArchiveX.Application.Preview;

namespace ArchiveX.Preview.Text;

/// <summary>
/// Read-only text and source-code preview. Content is decoded, never interpreted: HTML, Markdown, scripts and
/// configuration files are shown as source. Text is read in chunks; at most <see cref="PreviewLimits.TextMaxBytes"/>
/// is held in memory, so multi-gigabyte logs open as quickly as small files.
/// </summary>
public sealed class TextPreviewProvider : IPreviewProvider
{
    private static readonly HashSet<ContentFormat> Formats = [ContentFormat.Text, ContentFormat.Empty];

    private readonly PreviewLimits _limits;

    public TextPreviewProvider(PreviewLimits limits) => _limits = limits ?? throw new ArgumentNullException(nameof(limits));

    public string Name => "Text";

    public PreviewKind Kind => PreviewKind.Text;

    public IReadOnlySet<ContentFormat> SupportedFormats => Formats;

    public PreviewCapabilities Capabilities => PreviewCapabilities.FullPreview | PreviewCapabilities.Facts;

    /// <summary>Text content, or an empty file whose name says it is text.</summary>
    public bool CanHandle(FileTypeInfo type) =>
        type is not null && (type.Format == ContentFormat.Text || type.Format == ContentFormat.Empty);

    public async Task<MediaFacts> ExtractFactsAsync(PreviewSource source, FileTypeInfo type, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        try
        {
            await using var file = SafeFile.OpenRead(source.Path);
            var header = new byte[Math.Min(file.Length, 8192)];
            await file.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            var (encoding, fallback) = TextEncodings.Choose(header, complete: header.Length >= file.Length);
            return new MediaFacts { TextEncoding = DisplayName(encoding, fallback) };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw SafeFile.Unreadable(ex);
        }
    }

    public async Task<IPreviewSession> OpenAsync(PreviewSource source, FileTypeInfo type, PreviewOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(type);
        FileStream? file = null;
        try
        {
            file = SafeFile.OpenRead(source.Path);
            var header = new byte[Math.Min(file.Length, 8192)];
            await file.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            var (encoding, fallback) = TextEncodings.Choose(header, complete: header.Length >= file.Length);
            file.Position = encoding.Preamble.Length > 0 && header.AsSpan().StartsWith(encoding.Preamble) ? encoding.Preamble.Length : 0;

            var session = new TextSession(source, type, file, encoding, fallback, TextLanguages.FromExtension(source.Extension), _limits);
            file = null;
            try
            {
                await session.LoadMoreAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Audit AUD-019: a session whose first load fails or is cancelled is never returned, so nobody else would
                // close its file handle (it stayed open until finalization).
                await session.DisposeAsync().ConfigureAwait(false);
                throw;
            }

            return session;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw SafeFile.Unreadable(ex);
        }
        finally
        {
            if (file is not null)
            {
                await file.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal static string DisplayName(Encoding encoding, bool fallback) =>
        fallback ? $"{encoding.WebName} (assumed)" : encoding.Preamble.Length > 0 ? $"{encoding.WebName} (BOM)" : encoding.WebName;

    /// <summary>Holds one shared read-only handle between chunks; releases it at the end, at the limit or on dispose.</summary>
    private sealed class TextSession : ITextPreviewSession
    {
        private readonly List<TextLine> _lines = [];
        private readonly StringBuilder _pending = new();
        private readonly Decoder _decoder;
        private readonly PreviewLimits _limits;
        private readonly int _maxLine;
        private FileStream? _file;
        private int _lineNumber = 1;
        private int _syntaxState;
        private bool _lastWasCr;
        private bool _pendingIsContinuation;

        public TextSession(PreviewSource source, FileTypeInfo type, FileStream file, Encoding encoding, bool fallback, TextLanguage language, PreviewLimits limits)
        {
            Source = source;
            Type = type;
            _file = file;
            _limits = limits;
            _maxLine = Math.Max(80, limits.TextMaxLineLength);
            _decoder = encoding.GetDecoder();
            EncodingName = DisplayName(encoding, fallback);
            EncodingIsFallback = fallback;
            Language = language;
            TotalBytes = file.Length;
            BytesLoaded = file.Position;
            Facts = new MediaFacts { TextEncoding = EncodingName };
            IsComplete = BytesLoaded >= TotalBytes;
        }

        public PreviewKind Kind => PreviewKind.Text;

        public PreviewSource Source { get; }

        public FileTypeInfo Type { get; }

        public MediaFacts Facts { get; }

        public string EncodingName { get; }

        public bool EncodingIsFallback { get; }

        public TextLanguage Language { get; }

        public IReadOnlyList<TextLine> Lines => _lines;

        public long BytesLoaded { get; private set; }

        public long TotalBytes { get; }

        public bool IsComplete { get; private set; }

        public bool LimitReached { get; private set; }

        public async Task<int> LoadMoreAsync(CancellationToken cancellationToken)
        {
            if (_file is null)
            {
                return 0;
            }

            var before = _lines.Count;
            var room = _limits.TextMaxBytes - BytesLoaded;
            if (room <= 0)
            {
                Finish(limit: true);
                return 0;
            }

            if (BytesLoaded > 0 && _lines.Count > 0)
            {
                SafeFile.EnsureUnchanged(Source); // later chunks must come from the same version of the file
            }

            var buffer = new byte[(int)Math.Min(_limits.TextChunkBytes, room)];
            int read;
            try
            {
                read = await _file.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw SafeFile.Unreadable(ex);
            }

            BytesLoaded += read;
            var atEnd = BytesLoaded >= TotalBytes || read == 0;
            var chars = new char[_decoder.GetCharCount(buffer, 0, read, flush: atEnd)];
            var count = _decoder.GetChars(buffer, 0, read, chars, 0, flush: atEnd);
            Append(chars.AsSpan(0, count));

            if (atEnd)
            {
                FlushPending(force: true);
                Finish(limit: false);
            }
            else if (BytesLoaded >= _limits.TextMaxBytes)
            {
                FlushPending(force: true);
                Finish(limit: true);
            }

            return _lines.Count - before;
        }

        private void Append(ReadOnlySpan<char> chars)
        {
            foreach (var c in chars)
            {
                if (c == '\n')
                {
                    if (!_lastWasCr)
                    {
                        EndLine();
                    }

                    _lastWasCr = false;
                    continue;
                }

                _lastWasCr = c == '\r';
                if (_lastWasCr)
                {
                    EndLine();
                    continue;
                }

                _pending.Append(c);
                if (_pending.Length >= _maxLine)
                {
                    FlushPending(force: false);
                }
            }
        }

        /// <summary>Emits the pending part of an over-long line as a display line; the rest continues on the next one.</summary>
        private void FlushPending(bool force)
        {
            if (_pending.Length == 0)
            {
                return;
            }

            if (force)
            {
                Emit(_pending.ToString(), endsLine: true);
                _pending.Clear();
                return;
            }

            var cut = _pending.Length;
            if (char.IsHighSurrogate(_pending[cut - 1]))
            {
                cut--; // never split a surrogate pair
            }

            Emit(_pending.ToString(0, cut), endsLine: false);
            _pending.Remove(0, cut);
        }

        private void EndLine()
        {
            Emit(_pending.ToString(), endsLine: true);
            _pending.Clear();
        }

        private void Emit(string text, bool endsLine)
        {
            var state = _syntaxState;
            SyntaxTokenizer.Tokenize(text, Language, ref _syntaxState, null);
            _lines.Add(new TextLine(_lineNumber, text, _pendingIsContinuation) { SyntaxState = state });
            _pendingIsContinuation = !endsLine;
            if (endsLine)
            {
                _lineNumber++;
            }
        }

        private void Finish(bool limit)
        {
            IsComplete = !limit;
            LimitReached = limit;
            _file?.Dispose();
            _file = null;
        }

        public ValueTask DisposeAsync()
        {
            _file?.Dispose();
            _file = null;
            return ValueTask.CompletedTask;
        }
    }
}
