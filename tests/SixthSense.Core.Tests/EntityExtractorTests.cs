using SixthSense.Core.Ingest;
using SixthSense.Core.Tests.Fakes;

namespace SixthSense.Core.Tests;

public class EntityExtractorTests
{
    [Fact]
    public async Task Long_documents_are_read_in_windows_and_merged()
    {
        var chat = new FakeChat(prompt => prompt.Contains("(part 1 of")
            ? """{"entities":[{"name":"Acme","type":"organization","description":"The company"},{"name":"Rocket","type":"product","description":"Product"}],"relations":[{"source":"Acme","target":"Rocket","description":"builds"}]}"""
            : """{"entities":[{"name":"acme","type":"organization","description":"Later"},{"name":"Mars","type":"place","description":"Planet"}],"relations":[{"source":"Rocket","target":"Mars","description":"flies to"},{"source":"Acme","target":"Rocket","description":"builds"}]}""");
        var paragraph = string.Join(" ", Enumerable.Repeat("word", 400));
        var markdown = string.Join("\n\n", Enumerable.Repeat(paragraph, 12)); // ~24k chars → 2+ windows

        var result = await new EntityExtractor(chat).ExtractAsync("Report", markdown, default);

        Assert.True(chat.Calls.Count >= 2);
        Assert.Equal(["Acme", "Rocket", "Mars"], result.Entities.Select(e => e.Name));
        Assert.Equal("The company", result.Entities[0].Description); // first window wins
        Assert.Equal(2, result.Relations.Count);                      // duplicate relation merged; Rocket→Mars kept
    }

    [Fact]
    public async Task Short_notes_use_a_single_call()
    {
        var chat = new FakeChat(_ => """{"entities":[],"relations":[]}""");
        await new EntityExtractor(chat).ExtractAsync("Short", "Just a line.", default);
        Assert.Single(chat.Calls);
        Assert.Contains("# Short\n", chat.Calls[0].Last().Text);
    }
}
