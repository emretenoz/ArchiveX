using System.Collections.Concurrent;
using ArchiveX.Application.Preview;
using ArchiveX.Application.Storage;
using ArchiveX.Preview.Tests.Fixtures;
using ArchiveX.Storage;
using ArchiveX.Tests.Support;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ArchiveX.Preview.Tests.Security;

/// <summary>
/// Phase 9 acceptance: logs contain operational metadata only — never PDF passwords or other secrets, and never file contents —
/// at every level, including Trace. Every log event written by every component is captured and searched.
/// </summary>
[Collection(nameof(SerialDecoderTests))]
public class LogPrivacyTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Passwords_and_file_contents_never_reach_the_log()
    {
        const string password = "Acik-Sesam-2026-Gizli";
        const string contentMarker = "CONTENT-MARKER-7f3a9c";
        var capture = new CapturingProvider();
        using var lib = await TestLibrary.CreateAsync(services =>
        {
            services.AddArchiveXStorage().AddArchiveXPreview();
            services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(capture));
        });
        var host = new PreviewHost(lib);

        var pdf = await host.AddReferencedFileAsync("secret.pdf", Synthetic.Pdf(1, userPassword: password));
        var text = await host.AddReferencedFileAsync("notes.txt", System.Text.Encoding.UTF8.GetBytes(contentMarker + "\nline two\n"));
        var preview = lib.Get<IPreviewService>();

        foreach (var attempt in new[] { null, "wrong-" + password, password })
        {
            var result = await preview.OpenAsync(pdf.Id, PreviewOptions.Default with { Password = attempt }, Ct);
            await using (result.Session)
            {
            }
        }

        var opened = await preview.OpenAsync(text.Id, PreviewOptions.Default, Ct);
        await using (opened.Session)
        {
        }

        await lib.Get<IThumbnailService>().GetAsync(text.Id, ThumbnailSize.Small, Ct);
        var importPath = Path.Combine(host.FilesRoot, "notes.txt");
        await lib.Get<IManagedImporter>().ImportAsync(new ImportRequest(importPath), null, Ct);

        Assert.NotEmpty(capture.Lines);
        var all = string.Join('\n', capture.Lines);
        Assert.DoesNotContain(password, all, StringComparison.Ordinal);
        Assert.DoesNotContain(contentMarker, all, StringComparison.Ordinal);
    }

    private sealed class CapturingProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingProvider owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                // The message, every structured property and the full exception text, as a file sink would write them.
                var properties = state is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? string.Join(' ', pairs.Select(p => p.Key + "=" + p.Value))
                    : string.Empty;
                owner.Lines.Enqueue($"{logLevel} {category} {formatter(state, exception)} {properties} {exception}");
            }
        }
    }
}
