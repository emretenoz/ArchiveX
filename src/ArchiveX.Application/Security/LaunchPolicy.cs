namespace ArchiveX.Application.Security;

/// <summary>
/// Which files "Open with the default app" may hand to Windows. ArchiveX never starts programs or scripts: a file is refused
/// when the path that would actually be launched, or the name the item is shown with, has a program, script, shortcut,
/// installer or disk-image extension, or when the path is not an ordinary file path (<see cref="PathPolicy"/>).
/// <para>
/// Windows picks the handler from the <b>launched path's</b> extension, which can differ from the item's name (a referenced
/// file renamed in place keeps its item), so both are checked at launch time — never only from an earlier UI state. Content
/// detection (PE headers) is applied by the caller on top of this list, and the app additionally asks Windows
/// (<c>AssocIsDangerous</c>). The list is a block list: an unknown handler registered for an unusual extension is a
/// residual risk recorded in docs/SECURITY.md.
/// </para>
/// </summary>
public static class LaunchPolicy
{
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
    {
        // Programs and libraries
        "exe", "com", "scr", "pif", "cpl", "dll", "sys", "ocx", "drv", "efi", "msc", "gadget",
        // Installers and packages
        "msi", "msp", "mst", "msu", "appx", "appxbundle", "msix", "msixbundle", "appinstaller", "application", "appref-ms",
        "xbap", "jnlp", "jar", "vsix", "vsto",
        // Shell scripts and script hosts
        "bat", "cmd", "ps1", "psm1", "psd1", "ps1xml", "ps2", "ps2xml", "psc1", "psc2", "msh", "msh1", "msh2", "mshxml",
        "msh1xml", "msh2xml", "vbs", "vbe", "vb", "vbscript", "js", "jse", "wsf", "wsh", "ws", "wsc", "sct", "hta",
        "py", "pyw", "pyz", "pyzw", "pyc", "pyo", "rb", "rbw", "pl", "sh", "bash",
        // Shortcuts, shell and configuration handlers
        "lnk", "url", "website", "inf", "ins", "isp", "reg", "scf", "chm", "settingcontent-ms", "library-ms", "search-ms",
        "searchconnector-ms", "theme", "themepack", "deskthemepack", "diagcab", "diagcfg", "diagpkg", "xnk", "job",
        // Office add-ins and code-bearing Access files
        "xll", "wll", "mde", "mda", "ade", "adp", "accde", "xla", "xlam", "ppa", "ppam",
        // Connection, query and sandbox definitions: opening one connects to, or runs commands chosen by, whoever wrote
        // the file. Neither this list nor AssocIsDangerous refused them (audit AUD-014, probed on Windows 11).
        "rdp", "wsb", "iqy", "dqy", "oqy", "rqy",
        // Disk images (mounting bypasses Mark-of-the-Web on the files inside)
        "iso", "img", "vhd", "vhdx",
    };

    /// <summary>True when the extension (with or without the leading dot) names a program, script or similar.</summary>
    public static bool IsBlockedExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        var ext = extension.Trim().TrimStart('.');
        return ext.Length > 0 && Blocked.Contains(ext);
    }

    /// <summary>
    /// Null when <paramref name="launchPath"/> may be opened with its default app, otherwise the reason it may not.
    /// <paramref name="displayName"/> is the name the user saw (the item's name).
    /// </summary>
    public static string? WhyRefused(string launchPath, string? displayName)
    {
        var check = PathPolicy.Check(launchPath);
        if (!check.IsValid)
        {
            return PathPolicy.Describe(check, "file path");
        }

        if (IsBlockedExtension(Path.GetExtension(check.FullPath)))
        {
            return "The file on disk is a program, script or shortcut. ArchiveX does not start programs or scripts.";
        }

        if (displayName is not null && IsBlockedExtension(Path.GetExtension(displayName.Trim())))
        {
            return "The item is a program, script or shortcut. ArchiveX does not start programs or scripts.";
        }

        return null;
    }
}
