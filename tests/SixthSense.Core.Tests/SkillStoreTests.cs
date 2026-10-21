using System.IO.Compression;
using System.Text;
using SixthSense.Core.Skills;

namespace SixthSense.Core.Tests;

public sealed class SkillStoreTests : IAsyncLifetime
{
    private TestStore _t = null!;
    private SkillStore Skills => _t.Store.Skills;

    public async Task InitializeAsync() => _t = await TestStore.CreateAsync();
    public async Task DisposeAsync() => await _t.DisposeAsync();

    private static string Md(string name, string description = "Does a thing. Use when asked to do the thing.", string body = "# Steps\n\n1. Do it.\n") =>
        $"---\nname: {name}\ndescription: {description}\n---\n\n{body}";

    private static SkillFileContent File(string path, string text) => new(path, Encoding.UTF8.GetBytes(text));

    [Fact]
    public void Create_reads_the_frontmatter_and_lists_files_skill_md_first()
    {
        var md = "---\nname: pdf-processing\ndescription: Extract PDF text. Use when handling PDFs.\nlicense: MIT\nallowed-tools: Bash(python:*) Read\nmetadata:\n  author: ada\n  version: \"1.0\"\n---\n\n# PDF\n";
        var d = Skills.Create(new SkillChange(md, [File("scripts/extract.py", "print('hi')"), File("references/REFERENCE.md", "# Ref")]));

        Assert.Equal("pdf-processing", d.Skill.Name);
        Assert.Equal("Extract PDF text. Use when handling PDFs.", d.Skill.Description);
        Assert.Equal("MIT", d.Skill.License);
        Assert.Equal("Bash(python:*) Read", d.Skill.AllowedTools);
        Assert.Equal("1.0", d.Skill.Metadata["version"]);
        Assert.Equal(["SKILL.md", "references/REFERENCE.md", "scripts/extract.py"], d.Files.Select(f => f.Path));
        Assert.All(d.Files, f => Assert.True(f.IsText));
        Assert.Equal(md, d.SkillMd);
        Assert.Single(Skills.List());
    }

    [Theory]
    [InlineData("PDF-Tools")]
    [InlineData("-pdf")]
    [InlineData("pdf-")]
    [InlineData("pdf--tools")]
    [InlineData("pdf tools")]
    public void Invalid_names_are_rejected(string name)
    {
        var e = Assert.Throws<SkillException>(() => Skills.Create(new SkillChange(Md(name))));
        Assert.Equal(SkillError.Invalid, e.Kind);
        Assert.Contains("not valid", e.Message);
    }

    [Fact]
    public void Missing_frontmatter_or_description_is_rejected()
    {
        Assert.Contains("frontmatter", Assert.Throws<SkillException>(() => Skills.Create(new SkillChange("# Just markdown"))).Message);
        Assert.Contains("description", Assert.Throws<SkillException>(() => Skills.Create(new SkillChange("---\nname: x\n---\nbody"))).Message);
        Assert.Contains("1024", Assert.Throws<SkillException>(() => Skills.Create(new SkillChange(Md("x", new string('a', 1025))))).Message);
    }

    [Fact]
    public void Unquoted_colons_in_values_are_accepted_like_other_clients_do()
    {
        var d = Skills.Create(new SkillChange(Md("review", "Reviews code. Use when: the user asks for a review")));
        Assert.Equal("Reviews code. Use when: the user asks for a review", d.Skill.Description);
    }

    [Theory]
    [InlineData("../evil.sh")]
    [InlineData("/etc/passwd")]
    [InlineData("scripts/../../x")]
    [InlineData("C:/x.txt")]
    [InlineData("a//b")]
    public void Paths_outside_the_skill_folder_are_rejected(string path)
    {
        var e = Assert.Throws<SkillException>(() => Skills.Create(new SkillChange(Md("safe"), [File(path, "x")])));
        Assert.Contains("not a valid file path", e.Message);
        Assert.False(Skills.Exists("safe"));
    }

    [Fact]
    public void Update_adds_and_deletes_files_and_keeps_dates_of_unchanged_ones()
    {
        var created = Skills.Create(new SkillChange(Md("notes"), [File("a.txt", "a"), File("b.txt", "b")]));
        Thread.Sleep(20);
        var updated = Skills.Update("notes", new SkillChange(Files: [File("c.txt", "c"), File("./a.txt", "a")], DeleteFiles: ["b.txt"]));

        Assert.Equal(["SKILL.md", "a.txt", "c.txt"], updated.Files.Select(f => f.Path));
        Assert.Equal(created.Files.Single(f => f.Path == "a.txt").ModifiedUtc, updated.Files.Single(f => f.Path == "a.txt").ModifiedUtc);
        Assert.NotEqual(created.Skill.Version, updated.Skill.Version);
        Assert.Equal(created.Skill.CreatedUtc, updated.Skill.CreatedUtc);
        Assert.Equal("c", Encoding.UTF8.GetString(Skills.GetFile("notes", "c.txt")!.Value.Data));
    }

    [Fact]
    public void A_new_name_in_skill_md_renames_the_skill_unless_it_is_taken()
    {
        Skills.Create(new SkillChange(Md("old-name"), [File("x.txt", "x")]));
        Skills.Create(new SkillChange(Md("taken")));

        Assert.Equal(SkillError.Conflict, Assert.Throws<SkillException>(() => Skills.Update("old-name", new SkillChange(Md("taken")))).Kind);

        var renamed = Skills.Update("old-name", new SkillChange(Md("new-name")));
        Assert.Equal("new-name", renamed.Skill.Name);
        Assert.Equal(["SKILL.md", "x.txt"], renamed.Files.Select(f => f.Path));
        Assert.Null(Skills.Get("old-name"));
        Assert.Equal(["new-name", "taken"], Skills.List().Select(s => s.Name));
    }

    [Fact]
    public void Create_conflicts_put_replaces_and_delete_removes()
    {
        Skills.Create(new SkillChange(Md("dup"), [File("old.txt", "x")]));
        Assert.Equal(SkillError.Conflict, Assert.Throws<SkillException>(() => Skills.Create(new SkillChange(Md("dup")))).Kind);

        var replaced = Skills.Put(new SkillChange(Md("dup", "New description here."), [File("new.txt", "y")]));
        Assert.Equal(["SKILL.md", "new.txt"], replaced.Files.Select(f => f.Path));
        Assert.Equal("New description here.", replaced.Skill.Description);

        Assert.Equal(SkillError.Invalid, Assert.Throws<SkillException>(() => Skills.Update("dup", new SkillChange(DeleteFiles: ["SKILL.md"]))).Kind);
        Assert.True(Skills.Delete("dup"));
        Assert.False(Skills.Delete("dup"));
        Assert.Empty(Skills.List());
    }

    [Fact]
    public void Binary_files_are_kept_byte_for_byte()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0, 1, 2, 255];
        var d = Skills.Create(new SkillChange(Md("art"), [new SkillFileContent("assets/logo.png", png)]));
        Assert.False(d.Files.Single(f => f.Path == "assets/logo.png").IsText);
        Assert.Equal(png, Skills.GetFile("art", "assets/logo.png")!.Value.Data);
    }

    [Fact]
    public void With_changes_name_description_and_body_and_keeps_other_fields()
    {
        var md = "---\nname: a\ndescription: Old.\nlicense: MIT\nmetadata:\n  version: \"1.0\"\n---\n\nOld body\n";
        var next = SkillMarkdown.With(md, name: "b", description: "New: with a colon.", body: "New body");
        var m = SkillMarkdown.Parse(next);

        Assert.Equal("b", m.Name);
        Assert.Equal("New: with a colon.", m.Description);
        Assert.Equal("MIT", m.License);
        Assert.Equal("1.0", m.Metadata["version"]);
        Assert.Contains("\"1.0\"", next); // stays a string for strict YAML readers
        Assert.Equal("New body", SkillMarkdown.Body(next).Trim());
        Assert.StartsWith("---\nname: b\n", next);

        var created = SkillMarkdown.Create("fresh", "Does things.", "# Fresh\n");
        Assert.Equal("---\nname: fresh\ndescription: Does things.\n---\n\n# Fresh\n", created);
    }

    [Fact]
    public void Split_finds_every_skill_in_a_zip_and_ignores_clutter()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }
            Add("skills/one/SKILL.md", Md("one"));
            Add("skills/one/scripts/run.sh", "echo 1");
            Add("skills/two/skill.md", Md("two"));
            Add("skills/two/inner/SKILL.md", Md("inner"));
            Add("skills/README.md", "not a skill");
            Add("__MACOSX/skills/one/._SKILL.md", "junk");
            Add("skills/one/.DS_Store", "junk");
        }
        ms.Position = 0;

        var found = SkillPackage.Split(SkillPackage.ReadZip(ms));
        Assert.Equal(["skills/one", "skills/two", "skills/two/inner"], found.Select(s => s.Folder));
        Assert.Equal(["SKILL.md", "scripts/run.sh"], found[0].Files.Select(f => f.Path).Order(StringComparer.Ordinal));
        Assert.Equal(["skill.md"], found[1].Files.Select(f => f.Path)); // the nested skill keeps its own files
        Assert.Equal("one", Skills.Put(new SkillChange(Files: found[0].Files)).Skill.Name);
        Assert.Equal("two", Skills.Put(new SkillChange(Files: found[1].Files)).Skill.Name);
    }

    [Fact]
    public void WriteZip_lays_skills_out_as_folders()
    {
        var d = Skills.Create(new SkillChange(Md("zipped"), [File("scripts/x.sh", "echo")]));
        var bytes = SkillPackage.WriteZip([(d.Skill.Name, Skills.GetAllFiles("zipped")!)]);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        Assert.Equal(["zipped/SKILL.md", "zipped/scripts/x.sh"], zip.Entries.Select(e => e.FullName));
    }
}
