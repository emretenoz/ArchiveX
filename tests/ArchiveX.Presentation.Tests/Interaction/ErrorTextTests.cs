using ArchiveX.App.Services;
using ArchiveX.Application.Catalog;
using ArchiveX.Application.Security;
using ArchiveX.Presentation.Tests.Support;
using Microsoft.Data.Sqlite;

namespace ArchiveX.Presentation.Tests.Interaction;

/// <summary>User-facing error mapping (Phase 11): type and code decide the message; raw OS/SQLite text is not shown.</summary>
public class ErrorTextTests
{
    private static IOException Win32(int code, string message = "os text") => new(message, unchecked((int)0x80070000) | code);

    public static TheoryData<Exception, ErrorKind> Cases => new()
    {
        { Faults.DiskFull(), ErrorKind.DiskFull },
        { Win32(0x70), ErrorKind.DiskFull },
        { Win32(0x27), ErrorKind.DiskFull },
        { new SqliteException("database or disk is full", 13), ErrorKind.DiskFull },
        { Faults.AccessDenied(), ErrorKind.AccessDenied },
        { Win32(5), ErrorKind.AccessDenied },
        { Faults.FileGone(), ErrorKind.Missing },
        { new DirectoryNotFoundException("x"), ErrorKind.Missing },
        { Win32(0x15), ErrorKind.Disconnected },
        { Win32(0x35), ErrorKind.Disconnected },
        { new DriveNotFoundException("x"), ErrorKind.Disconnected },
        { Win32(0x20), ErrorKind.InUse },
        { new PathTooLongException("x"), ErrorKind.PathTooLong },
        { new UnsafePathException("junction"), ErrorKind.UnsafePath },
        { new SqliteException("busy", 5), ErrorKind.DatabaseBusy },
        { new SqliteException("locked", 6), ErrorKind.DatabaseBusy },
        { new SqliteException("malformed", 11), ErrorKind.DatabaseCorrupt },
        { new SqliteException("not a db", 26), ErrorKind.DatabaseCorrupt },
        { new SqliteException("io", 10), ErrorKind.DatabaseUnavailable },
        { new CatalogConflictException("A tag with this name already exists."), ErrorKind.Conflict },
        { new CatalogNotFoundException("gone"), ErrorKind.NotFound },
        { new CatalogException("Collections cannot be nested deeper."), ErrorKind.Domain },
        { new InvalidOperationException("This folder is already registered."), ErrorKind.Domain },
        { new OperationCanceledException(), ErrorKind.Cancelled },
        { new ObjectDisposedException("session"), ErrorKind.Unexpected },
        { new IOException("odd"), ErrorKind.Unexpected },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void Exceptions_are_classified_by_type_and_code(Exception ex, ErrorKind expected) =>
        Assert.Equal(expected, ErrorText.Classify(ex));

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void Every_kind_with_its_own_message_has_a_resource_in_both_languages(string language)
    {
        var l = new ResourceFileLocalizer(language);
        foreach (var kind in Enum.GetValues<ErrorKind>().Where(k => k is not (ErrorKind.Domain or ErrorKind.Unexpected)))
        {
            Assert.False(string.IsNullOrWhiteSpace(l.GetString("Error_" + kind)));
        }

        Assert.Contains("{0}", l.GetString("Error_UnexpectedDetail"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_disk_full_database_write_is_described_without_the_sqlite_text()
    {
        var l = new ResourceFileLocalizer("tr-TR");
        var text = ErrorText.Describe(new SqliteException("SQLite Error 13: 'database or disk is full'.", 13), l);

        Assert.Equal(l.GetString("Error_DiskFull"), text);
        Assert.DoesNotContain("SQLite", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Domain_messages_are_kept_and_unexpected_ones_are_wrapped()
    {
        var l = new ResourceFileLocalizer();

        Assert.Equal("Collections cannot be nested deeper.", ErrorText.Describe(new CatalogException("Collections cannot be nested deeper."), l));
        Assert.Equal(l.Format("Error_UnexpectedDetail", "odd"), ErrorText.Describe(new IOException("odd"), l));
        Assert.Equal(l.GetString("Common_ErrorTitle"), ErrorText.Describe(new IOException("odd"), l, "Common_ErrorTitle"));
    }

    [Fact]
    public void Operational_failures_are_survivable_and_defects_are_not()
    {
        Assert.True(ErrorText.IsOperational(Faults.DiskFull()));
        Assert.True(ErrorText.IsOperational(new SqliteException("x", 1)));
        Assert.True(ErrorText.IsOperational(Faults.AccessDenied()));
        Assert.False(ErrorText.IsOperational(new NotImplementedException()));
        Assert.False(ErrorText.IsOperational(new KeyNotFoundException()));
    }
}
