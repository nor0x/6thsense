using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using SixthSense.Core.Ingest;
using SixthSense.Core.Skills;
using SixthSense.Hosting;

namespace SixthSense.Endpoints;

/// <summary>A file sent to create or change a skill: text as <see cref="Content"/>, anything else as <see cref="ContentBase64"/>.</summary>
public sealed record SkillFileInput(string Path, string? Content = null, string? ContentBase64 = null);

/// <summary>
/// Creates or changes a skill. Either a complete <see cref="SkillMd"/>, or the parts of it: <see cref="Name"/>,
/// <see cref="Description"/> and <see cref="Instructions"/> (the markdown body) replace those in SKILL.md and keep the
/// rest of its frontmatter. When updating, a new <see cref="Name"/> renames the skill.
/// </summary>
public sealed record SkillWriteRequest(
    string? Name = null,
    string? Description = null,
    string? Instructions = null,
    string? SkillMd = null,
    IReadOnlyList<SkillFileInput>? Files = null,
    IReadOnlyList<string>? DeleteFiles = null,
    bool ReplaceFiles = false);

/// <summary>The user's Agent Skills (agentskills.io): list, read, create, change, delete, import and download as zip.</summary>
public static class SkillEndpoints
{
    public static RouteGroupBuilder MapSkillApi(this RouteGroupBuilder api)
    {
        var skills = api.MapGroup("/skills");

        skills.MapGet("", async (CurrentKnowledge k) => (await k.StoreAsync()).Skills.List());

        skills.MapGet("/{name}", async (string name, CurrentKnowledge k) =>
            (await k.StoreAsync()).Skills.Get(name) is { } d ? Results.Ok(d) : NotFound(name));

        skills.MapPost("", async (SkillWriteRequest request, CurrentKnowledge k) =>
        {
            var store = (await k.StoreAsync()).Skills;
            return Handle(() =>
            {
                var d = Save(store, null, request);
                return Results.Created($"/api/v1/skills/{d.Skill.Name}", d);
            });
        });

        skills.MapPut("/{name}", async (string name, SkillWriteRequest request, CurrentKnowledge k) =>
        {
            var store = (await k.StoreAsync()).Skills;
            return Handle(() => Results.Ok(Save(store, name, request)));
        })
        .WithMetadata(new RequestSizeLimitAttribute(40_000_000));

        skills.MapDelete("/{name}", async (string name, CurrentKnowledge k) =>
            (await k.StoreAsync()).Skills.Delete(name) ? Results.NoContent() : NotFound(name));

        // One file of a skill. Never rendered as part of the app: images inline, text as plain text, the rest as a download.
        skills.MapGet("/{name}/files/{**path}", async (string name, string path, bool? inline, HttpContext http, CurrentKnowledge k) =>
        {
            if ((await k.StoreAsync()).Skills.GetFile(name, path) is not { } file) return Results.NotFound();
            var fileName = Path.GetFileName(file.Info.Path);
            var type = file.Info.IsText ? "text/plain; charset=utf-8" : DocumentImporter.ContentType(fileName);
            var show = (inline ?? false) && (file.Info.IsText || type is "image/png" or "image/jpeg" or "image/gif" or "image/webp");
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "sandbox";
            if (show) http.Response.Headers.ContentDisposition = new ContentDispositionHeaderValue("inline") { FileNameStar = fileName }.ToString();
            return Results.File(file.Data, type, show ? null : fileName, lastModified: file.Info.ModifiedUtc);
        });

        skills.MapGet("/{name}/download", async (string name, CurrentKnowledge k) =>
        {
            var store = (await k.StoreAsync()).Skills;
            return store.GetAllFiles(name) is { } files
                ? Results.File(SkillPackage.WriteZip([(name, files)]), "application/zip", $"{name}.zip")
                : NotFound(name);
        });

        // Zip files (one skill, a folder of skills, several), loose SKILL.md files, or a dropped folder (with "paths" giving
        // each file's relative path). Every folder with a SKILL.md becomes a skill.
        skills.MapPost("/import", async (HttpRequest request, bool? replace, CurrentKnowledge k) =>
        {
            var form = await request.ReadFormAsync();
            var paths = form["paths"];
            var files = new List<SkillFileContent>();
            for (var i = 0; i < form.Files.Count; i++)
            {
                var f = form.Files[i];
                await using var s = f.OpenReadStream();
                if (f.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    try { files.AddRange(SkillPackage.ReadZip(s)); }
                    catch (InvalidDataException) { return Problem($"'{f.FileName}' is not a valid zip file."); }
                    catch (SkillException e) { return Problem(e.Message); }
                    continue;
                }
                using var ms = new MemoryStream();
                await s.CopyToAsync(ms);
                files.Add(new SkillFileContent(i < paths.Count && !string.IsNullOrEmpty(paths[i]) ? paths[i]! : f.FileName, ms.ToArray()));
            }
            var uploads = SkillPackage.Split(files);
            if (uploads.Count == 0) return Problem("No skill found: a skill is a folder (or zip) with a SKILL.md in it.");
            return Results.Ok((await k.StoreAsync()).Skills.Import(uploads, replace ?? false));
        })
        .DisableAntiforgery()
        .WithMetadata(new RequestSizeLimitAttribute(100_000_000));

        api.MapGet("/export/skills", async (CurrentKnowledge k) =>
        {
            var store = (await k.StoreAsync()).Skills;
            var all = store.List().Select(s => (s.Name, store.GetAllFiles(s.Name) ?? [])).ToList();
            return Results.File(SkillPackage.WriteZip(all), "application/zip", "skills.zip");
        });

        return skills;
    }

    /// <summary>Creates (<paramref name="current"/> null) or changes a skill; shared by the REST API and the MCP tools.</summary>
    internal static SkillDetail Save(SkillStore store, string? current, SkillWriteRequest r)
    {
        var files = r.Files?.Select(ToContent).ToList();
        var md = r.SkillMd;
        if (r.Name is not null || r.Description is not null || r.Instructions is not null)
        {
            string baseMd;
            if (md is not null) baseMd = md;
            else if (current is not null) baseMd = (store.Get(current) ?? throw SkillException.NotFound(current)).SkillMd;
            else baseMd = files?.FirstOrDefault(f => f.Path.Equals(SkillMarkdown.FileName, StringComparison.OrdinalIgnoreCase)) is { } given
                ? Encoding.UTF8.GetString(given.Data) : "";
            if (current is null && baseMd.Length == 0 && (string.IsNullOrWhiteSpace(r.Name) || string.IsNullOrWhiteSpace(r.Description)))
                throw SkillException.Invalid("A new skill needs a name and a description (what it does and when to use it), or a complete SKILL.md.");
            md = SkillMarkdown.With(baseMd, r.Name, r.Description, r.Instructions);
        }
        var change = new SkillChange(md, files, r.DeleteFiles, r.ReplaceFiles);
        return current is null ? store.Create(change) : store.Update(current, change);
    }

    internal static SkillFileContent ToContent(SkillFileInput f)
    {
        if (f.Content is not null && f.ContentBase64 is not null) throw SkillException.Invalid($"'{f.Path}': give either content or contentBase64, not both.");
        if (f.ContentBase64 is not null)
        {
            try { return new SkillFileContent(f.Path, Convert.FromBase64String(f.ContentBase64)); }
            catch (FormatException) { throw SkillException.Invalid($"'{f.Path}': contentBase64 is not valid base64."); }
        }
        return new SkillFileContent(f.Path, Encoding.UTF8.GetBytes(f.Content ?? ""));
    }

    internal static IResult Handle(Func<IResult> action)
    {
        try { return action(); }
        catch (SkillException e)
        {
            return e.Kind switch
            {
                SkillError.NotFound => Results.Problem(e.Message, statusCode: StatusCodes.Status404NotFound),
                SkillError.Conflict => Results.Problem(e.Message, statusCode: StatusCodes.Status409Conflict),
                _ => Problem(e.Message),
            };
        }
    }

    private static IResult Problem(string message) => Results.Problem(message, statusCode: StatusCodes.Status400BadRequest);
    private static IResult NotFound(string name) => Results.Problem($"No skill named '{name}'.", statusCode: StatusCodes.Status404NotFound);
}
