using ArchiveX.App.Services;
using ArchiveX.Presentation.Tests.Support;

namespace ArchiveX.Presentation.Tests;

/// <summary>Check #2: row buttons name their row (CHECK2-027); Undo and Roll back never share a word (CHECK2-014).</summary>
public class Check2WordingTests
{
    /// <summary>Every resource that names the roll-back of an interrupted operation (journal recovery), as opposed to Undo.</summary>
    private static readonly string[] RollBackKeys =
    [
        "FileOp_Outcome_RolledBack", "FileOp_Count_RolledBack", "FileOp_RollingBack", "FileOp_Status_RolledBack", "FileOp_Status_RollingBack",
        "RowAction_OperationRollBack", "Operations_RollBackTitle", "Operations_RollBackConfirm", "Activity_fileop_rolledback",
        "Operations_RollBackButton.[using:Microsoft.UI.Xaml.Controls]ToolTipService.ToolTip",
        // Final re-audit §4 (CHECK2-014 residual): three texts still said "geri al" for roll back.
        "FileOp_Preview_NeverOverwrite", "Operations_CancelText", "Operations_Explanation.Text",
    ];

    /// <summary>Resources that name Undo of a completed operation.</summary>
    private static readonly string[] UndoKeys = ["FileOp_UndoButton", "FileOp_Kind_Undo", "FileOp_UndoState_Undone", "FileOp_Approve_Undo"];

    [Theory]
    [InlineData("en-US", "Resume", "undo")]
    [InlineData("tr-TR", "Sürdür", "geri al")]
    public void Undo_and_roll_back_are_distinct_words(string language, string _, string undoStem)
    {
        var l = new ResourceFileLocalizer(language);
        foreach (var key in RollBackKeys)
        {
            Assert.DoesNotContain(undoStem, l.GetString(key), StringComparison.CurrentCultureIgnoreCase);
        }

        Assert.All(UndoKeys, key => Assert.Contains(undoStem, l.GetString(key), StringComparison.CurrentCultureIgnoreCase));
        Assert.NotEqual(l.GetString("RowAction_OperationRollBack"), l.GetString("FileOp_UndoButton").TrimEnd('…', '.'));
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("tr-TR")]
    public void Row_buttons_name_their_row_and_two_rows_are_distinguishable(string language)
    {
        var l = new ResourceFileLocalizer(language);
        var first = RowActionNames.For(l, "RowAction_TaskResume", "Scan of C:\\Arşiv");
        var second = RowActionNames.For(l, "RowAction_TaskResume", "Scan of D:\\Fotoğraflar");
        Assert.StartsWith(l.GetString("RowAction_TaskResume"), first, StringComparison.Ordinal);
        Assert.Contains("C:\\Arşiv", first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Row_text_is_neutralised_and_bounded()
    {
        var l = new ResourceFileLocalizer();
        var name = RowActionNames.For(l, "RowAction_OperationCancel", "Move of evil\u202Etxt.exe\r\n" + new string('x', 1000));
        Assert.DoesNotContain('\u202E', name);
        Assert.DoesNotContain('\n', name);
        Assert.True(name.Length < RowActionNames.MaxContextLength + 40, name.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(l.GetString("RowAction_OperationCancel"), RowActionNames.For(l, "RowAction_OperationCancel", "  "));
    }

    /// <summary>CHECK2-017: a right-to-left override in a file name cannot reorder what a file-operation preview row shows.</summary>
    [Fact]
    public void File_operation_rows_neutralise_bidi_controls_without_shortening_paths()
    {
        var longPath = @"C:\" + string.Join(@"\", Enumerable.Repeat("Klasör", 60)) + @"\rapor.txt";
        var row = new App.ViewModels.FileOperationRowView("fatura\u202Efdp.exe", "Copy", longPath + "\u2066", isProblem: false);
        Assert.DoesNotContain('\u202E', row.Name);
        Assert.DoesNotContain('\u2066', row.Detail);
        Assert.StartsWith(longPath, row.Detail, StringComparison.Ordinal); // nothing cut off
        Assert.DoesNotContain('\u202E', row.AutomationName);
    }
}
