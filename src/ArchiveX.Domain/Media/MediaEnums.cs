namespace ArchiveX.Domain.Media;

/// <summary>
/// What the last media analysis of an item concluded (Phase 13, docs/MEDIA_INTELLIGENCE.md). Values are persisted
/// (<c>MediaInfo.state</c>) and used in saved searches; they must never change.
/// </summary>
public enum MediaAnalysisState
{
    /// <summary>Facts were read (some values may still be absent: only what the file declares is recorded).</summary>
    Analyzed = 0,

    /// <summary>The format, or the codec it needs, is not supported on this PC. Nothing is guessed.</summary>
    Unsupported = 1,

    /// <summary>The file could not be decoded: damaged, truncated or not what its header claims.</summary>
    Damaged = 2,

    /// <summary>The file or the image it declares is larger than the analysis limits; it was not decoded.</summary>
    TooLarge = 3,

    /// <summary>Reading took longer than the time allowed for one file.</summary>
    TimedOut = 4,

    /// <summary>
    /// Search value only, never stored: the item has no analysis record (not analyzed yet, analysis off, or every copy was
    /// unreachable so far).
    /// </summary>
    NotAnalyzed = 9,
}

/// <summary>Shape of a picture or video frame as displayed (rotation applied). Values are persisted in saved searches.</summary>
public enum MediaOrientation
{
    Landscape = 1,
    Portrait = 2,
    Square = 3,
}

/// <summary>What a media record describes. Values are persisted (<c>MediaInfo.category</c>).</summary>
public enum MediaCategory
{
    Image = 1,
    Video = 2,
    Audio = 3,
}
