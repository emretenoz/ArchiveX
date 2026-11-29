// Paste into tests/ArchiveX.Integration.Tests/Hybrid/MultiStorageTests.cs (uses its private Rig).
    // Re-audit probe: the removed folder was renamed in Explorer before the user adds it again. Is there any way back for its items?
    [Fact]
    public async Task Reaudit_items_of_a_removed_folder_that_was_renamed_can_still_be_brought_back()
    {
        using var rig = await Rig.CreateAsync();
        await rig.ScanAsync();
        await RemoveFolderAsync(rig);
        var ids = (await rig.ItemsAsync(trashed: true)).Select(i => i.Id).ToList();
        var renamed = rig.Root + " yeni";
        Directory.Move(rig.Root, renamed);
        var log = TestContext.Current.TestOutputHelper!;

        string addNew, addOld;
        try { var s = await rig.Sources.RegisterAsync(renamed, null, Ct); addNew = "registered, id same as old: " + (s.Id == rig.Source.Id); }
        catch (Exception ex) { addNew = ex.GetType().Name + ": " + ex.Message; }
        try { await rig.Sources.RegisterAsync(rig.Root, null, Ct); addOld = "registered"; }
        catch (Exception ex) { addOld = ex.GetType().Name + ": " + ex.Message; }
        var restore = await rig.Library.Catalog.RestoreFromTrashAsync(ids, Ct);
        log.WriteLine("add renamed folder: " + addNew);
        log.WriteLine("add old (now missing) path: " + addOld);
        log.WriteLine($"restore from Trash: restored {restore.Restored}, folders to add again: {string.Join("; ", restore.FoldersToAddAgain)}");
        log.WriteLine($"still trashed: {(await rig.ItemsAsync(trashed: true)).Count}; active: {(await rig.ItemsAsync()).Count}; listed sources: {(await rig.Sources.ListAsync(Ct)).Count}");
        Assert.Empty(await rig.ItemsAsync(trashed: true));
    }

