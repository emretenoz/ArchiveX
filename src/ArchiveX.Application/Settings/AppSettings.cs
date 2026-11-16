namespace ArchiveX.Application.Settings;

public enum ThemePreference
{
    System = 0,
    Light = 1,
    Dark = 2,
}

public enum LanguagePreference
{
    System = 0,
    English = 1,
    Turkish = 2,
}

/// <summary>
/// User interface preferences stored per Windows user.
/// Library data (items, sources, storage roots) lives in the library database, not here.
/// </summary>
public sealed record AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    public LanguagePreference Language { get; init; } = LanguagePreference.System;
}
