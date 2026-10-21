namespace SixthSense.Sync.Tests;

public class ReconcilePlannerTests
{
    private static readonly char S = Path.DirectorySeparatorChar;

    private static SyncItem Folder(string id, string parent, string name) =>
        new(id, parent, name, SyncIds.Folder, 0, null, DateTime.UnixEpoch, null, null, name, "ready", null);

    private static SyncItem File(string id, string parent, string name, string hash = "h1") =>
        new(id, parent, name, SyncIds.File, 10, hash, DateTime.UnixEpoch, Guid.NewGuid(), null, null, "ready", null);

    private static TreeIndex Tree(params SyncItem[] items) =>
        new(new SyncTree("v", "c", [Folder(SyncIds.Root, null!, "") with { ParentId = null }, .. items]));

    private static Dictionary<string, string?> Hashes(params (string Id, string Hash)[] h) => h.ToDictionary(x => x.Id, x => (string?)x.Hash);

    [Fact]
    public void Creates_folders_parents_first_then_files()
    {
        var tree = Tree(File("n1", "t2", "a.pdf"), Folder("t2", "t1", "Sub"), Folder("t1", SyncIds.Root, "Top"));
        var ops = ReconcilePlanner.Plan(tree, [], Hashes());

        Assert.Equal([SyncOpKind.CreateFolder, SyncOpKind.CreateFolder, SyncOpKind.CreateFile], ops.Select(o => o.Kind));
        Assert.Equal(["Top", $"Top{S}Sub", $"Top{S}Sub{S}a.pdf"], ops.Select(o => o.To));
    }

    [Fact]
    public void Moves_and_renames_follow_the_server_and_children_follow_their_folder()
    {
        var tree = Tree(Folder("t1", SyncIds.Root, "Renamed"), File("n1", "t1", "a.pdf"), Folder("t2", SyncIds.Root, "Other"), File("n2", "t2", "b.txt"));
        var local = new[]
        {
            new LocalEntry("t1", "Old", true), new LocalEntry("n1", $"Old{S}a.pdf", false),
            new LocalEntry("t2", "Other", true), new LocalEntry("n2", $"Old{S}b.txt", false),
        };
        var ops = ReconcilePlanner.Plan(tree, local, Hashes(("n1", "h1"), ("n2", "h1")));

        Assert.Equal(2, ops.Count);
        Assert.Equal(new SyncOp(SyncOpKind.MoveFolder, "t1", "Old", "Renamed", tree.Get("t1")), ops[0]);
        // n1 moved along with its folder; n2 must still move (from its rebased location)
        Assert.Equal(new SyncOp(SyncOpKind.MoveFile, "n2", $"Renamed{S}b.txt", $"Other{S}b.txt", tree.Get("n2")), ops[1]);
    }

    [Fact]
    public void New_content_updates_files_unless_they_have_local_edits()
    {
        var tree = Tree(Folder("t1", SyncIds.Root, "A"), File("n1", "t1", "a.md", "new"), File("n2", "t1", "b.md", "new"));
        var local = new[] { new LocalEntry("t1", "A", true), new LocalEntry("n1", $"A{S}a.md", false), new LocalEntry("n2", $"A{S}b.md", false, InSync: false) };
        var ops = ReconcilePlanner.Plan(tree, local, Hashes(("n1", "old"), ("n2", "old")));

        var op = Assert.Single(ops);
        Assert.Equal(SyncOpKind.UpdateFile, op.Kind);
        Assert.Equal("n1", op.Id);
    }

    [Fact]
    public void Deletes_what_the_server_dropped_files_first_folders_deepest_last_but_keeps_fresh_uploads_and_edits()
    {
        var tree = Tree(Folder("t1", SyncIds.Root, "Keep"), File("n1", "t1", "moved.pdf"));
        var local = new[]
        {
            new LocalEntry("t1", "Keep", true),
            new LocalEntry("old", "Gone", true), new LocalEntry("old2", $"Gone{S}Deeper", true),
            new LocalEntry("n1", $"Gone{S}Deeper{S}moved.pdf", false),
            new LocalEntry("x", $"Gone{S}x.pdf", false),
            new LocalEntry("fresh", "Keep" + S + "fresh.pdf", false),
            new LocalEntry("edited", "Keep" + S + "edited.pdf", false, InSync: false),
        };
        var ops = ReconcilePlanner.Plan(tree, local, Hashes(("n1", "h1")), keep: new HashSet<string> { "fresh" });

        Assert.Equal(
            [(SyncOpKind.DeleteFile, "x"), (SyncOpKind.MoveFile, "n1"), (SyncOpKind.DeleteFolder, "old2"), (SyncOpKind.DeleteFolder, "old")],
            ops.Select(o => (o.Kind, o.Id)));
    }

    [Fact]
    public void Items_whose_id_changed_but_are_already_in_place_are_rebound_not_recreated()
    {
        // The user renamed "Ideas" to "Ideas 2026" (and its subfolder moved along); user folders are identified by path on the server.
        var tree = Tree(Folder("folder:ideas 2026", SyncIds.Root, "Ideas 2026"), Folder("folder:ideas 2026/sub", "folder:ideas 2026", "Sub"),
            File("n1", "folder:ideas 2026/sub", "a.md"));
        var local = new[]
        {
            new LocalEntry("folder:ideas", "Ideas 2026", true), new LocalEntry("folder:ideas/sub", $"Ideas 2026{S}Sub", true),
            new LocalEntry("n1", $"Ideas 2026{S}Sub{S}a.md", false),
        };
        var ops = ReconcilePlanner.Plan(tree, local, Hashes(("n1", "h1")));

        Assert.Equal([(SyncOpKind.Rebind, "folder:ideas 2026"), (SyncOpKind.Rebind, "folder:ideas 2026/sub")], ops.Select(o => (o.Kind, o.Id)));
        Assert.Equal("Ideas 2026", ops[0].From);
    }

    [Fact]
    public void Tree_paths_ignore_detached_items()
    {
        var tree = Tree(Folder("t1", SyncIds.Root, "A"), File("n1", "missing", "x.pdf"));
        Assert.Equal("A", tree.RelativePath("t1"));
        Assert.Null(tree.RelativePath("n1"));
        Assert.DoesNotContain(tree.CreationOrder(), i => i.Id == "n1");
    }

    [Theory]
    [InlineData("desktop.ini", true)]
    [InlineData("~$report.docx", true)]
    [InlineData("download.crdownload", true)]
    [InlineData("report.docx", false)]
    [InlineData(".env", false)]
    public void Ignores_os_and_editor_temp_files(string name, bool ignored) => Assert.Equal(ignored, SyncRules.IsIgnored(name));

    [Fact]
    public void A_draft_that_becomes_a_skill_is_rebound_in_place_not_downloaded_again()
    {
        // Before: a folder dropped into Skills, uploaded file by file (a draft). After: the server made it a skill at the same paths.
        var tree = Tree(
            Folder(SyncIds.Skills, SyncIds.Root, "Skills"),
            Folder("skill:pdf", SyncIds.Skills, "pdf"), Folder("skill:pdf/scripts", "skill:pdf", "scripts"),
            File("skillfile:pdf/SKILL.md", "skill:pdf", "SKILL.md", "md"), File("skillfile:pdf/scripts/x.py", "skill:pdf/scripts", "x.py", "py"));
        var local = new[]
        {
            new LocalEntry(SyncIds.Skills, "Skills", true),
            new LocalEntry("skilldraft:pdf", $"Skills{S}pdf", true), new LocalEntry("skilldraft:pdf/scripts", $"Skills{S}pdf{S}scripts", true),
            new LocalEntry("skilldraftfile:pdf/SKILL.md", $"Skills{S}pdf{S}SKILL.md", false),
            new LocalEntry("skilldraftfile:pdf/scripts/x.py", $"Skills{S}pdf{S}scripts{S}x.py", false),
        };
        var ops = ReconcilePlanner.Plan(tree, local, Hashes(("skilldraftfile:pdf/SKILL.md", "md"), ("skilldraftfile:pdf/scripts/x.py", "py")));

        Assert.All(ops, o => Assert.Equal(SyncOpKind.Rebind, o.Kind));
        Assert.Equal(["skill:pdf", "skill:pdf/scripts", "skillfile:pdf/SKILL.md", "skillfile:pdf/scripts/x.py"], ops.Select(o => o.Id).Order(StringComparer.Ordinal));
        Assert.True(SyncIds.IsInSkill("skilldraftfile:pdf/SKILL.md"));
        Assert.False(SyncIds.IsInSkill(SyncIds.Skills));
    }
}
