using System.CommandLine;
using SixthSense.Core;
using SixthSense.Core.Ingest;
using SixthSense.Core.Storage;
using SixthSense.Gateway;
using SixthSense.Hosting;
using SixthSense.Mcp;

var fileArg = new Argument<string>("file")
{
    Description = "Knowledge file (a LiteGraph SQLite database). Created if missing.",
    DefaultValueFactory = _ => "knowledge.db",
    Arity = ArgumentArity.ZeroOrOne,
};
var portOption = new Option<int>("--port", "-p") { Description = "Port to listen on", DefaultValueFactory = _ => 7070 };
var noOpenOption = new Option<bool>("--no-open") { Description = "Don't open the browser" };

// sixthsense serve [file]  — local, single user, UI + API + MCP on 127.0.0.1
var serve = new Command("serve", "Open a knowledge file locally in the browser (UI, REST API and MCP endpoint).") { fileArg, portOption, noOpenOption };
serve.SetAction(async (parse, ct) =>
{
    await AppFactory.CreateWeb(parse.GetValue(fileArg), parse.GetValue(portOption), !parse.GetValue(noOpenOption), []).RunAsync(ct);
    return 0;
});

// sixthsense host  — multi-user hosted API (one knowledge file per user)
var hostPort = new Option<int?>("--port", "-p") { Description = "Port to listen on (defaults to ASPNETCORE_URLS)" };
var host = new Command("host", "Run the hosted multi-user server (magic-link sign-in and API keys, one knowledge file per user).") { hostPort };
host.SetAction(async (parse, ct) =>
{
    await AppFactory.CreateWeb(null, parse.GetValue(hostPort), false, []).RunAsync(ct);
    return 0;
});

// sixthsense mcp <file>  — stdio MCP server for Claude Desktop / Claude Code / other agents
var mcpFile = new Argument<string>("file") { Description = "Knowledge file" };
var mcp = new Command("mcp", "Run an MCP server over stdio for a knowledge file.") { mcpFile };
mcp.SetAction(async (parse, ct) =>
{
    var file = parse.GetValue(mcpFile)!;
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
    builder.Configuration.AddSixthSenseConfiguration(file);
    builder.Configuration["Storage:LocalFile"] = Path.GetFullPath(file);
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
    builder.Services.AddSixthSenseCore(builder.Configuration);
    builder.Services.AddSingleton<IUserContext, LocalUserContext>();
    builder.Services.AddScoped<CurrentKnowledge>();
    builder.AddConnectorHosting(local: true);
    builder.Services.AddGateway();
    builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<KnowledgeTools>().WithTools<SkillTools>().WithTools<ConnectorTools>()
        .WithGateway().WithActivityLog();
    await builder.Build().RunAsync(ct);
    return 0;
});

// sixthsense reindex <file> [--force]
var reindexFile = new Argument<string>("file") { Description = "Knowledge file" };
var forceOption = new Option<bool>("--force") { Description = "Re-process every note, even unchanged ones" };
var reindex = new Command("reindex", "Re-chunk, re-embed and re-extract notes, then reorganize topics.") { reindexFile, forceOption };
reindex.SetAction(async (parse, ct) =>
{
    var file = parse.GetValue(reindexFile)!;
    var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory });
    builder.Configuration.AddSixthSenseConfiguration(file);
    builder.Configuration["Storage:LocalFile"] = Path.GetFullPath(file);
    builder.Services.AddSixthSenseCore(builder.Configuration);
    using var app = builder.Build();
    var store = await app.Services.GetRequiredService<KnowledgeFileRegistry>().GetAsync(KnowledgeFileRegistry.LocalUser);
    var pipeline = app.Services.GetRequiredService<IngestPipeline>();
    var snapshot = await store.GetSnapshotAsync(ct);
    var i = 0;
    foreach (var id in snapshot.Notes.Keys)
    {
        await pipeline.ProcessNoteAsync(store, id, parse.GetValue(forceOption), ct);
        Console.WriteLine($"[{++i}/{snapshot.Notes.Count}] {snapshot.Notes[id].Data.Title}");
    }
    await app.Services.GetRequiredService<SixthSense.Core.Topics.TopicService>().ReorganizeAsync(store, ct);
    Console.WriteLine("Done.");
    return 0;
});

// sixthsense user add <name> | user list  — hosted mode user management
var userName = new Argument<string>("name") { Description = "Display name" };
var userEmail = new Option<string?>("--email") { Description = "Email address, so the user can also sign in with a magic link" };
var userAdd = new Command("add", "Create a hosted user and print their API key.") { userName, userEmail };
userAdd.SetAction(parse =>
{
    var (user, key) = HostedUsers().Create(parse.GetValue(userName)!, parse.GetValue(userEmail));
    Console.WriteLine($"Created user {user.Name} ({user.Id}).\nAPI key (shown once): {key}");
    return 0;
});
var userList = new Command("list", "List hosted users.");
userList.SetAction(_ =>
{
    foreach (var u in HostedUsers().List()) Console.WriteLine($"{u.Id}  {u.Name}  {u.Email ?? "-"}  {u.CreatedUtc:u}");
    return 0;
});
var user = new Command("user", "Manage hosted users.") { userAdd, userList };

var root = new RootCommand("SixthSense — your knowledge, any model.") { serve, host, mcp, reindex, user };
// Running the binary without arguments opens ./knowledge.db, so a double-click just works.
root.SetAction(async (_, ct) =>
{
    await AppFactory.CreateWeb("knowledge.db", 7070, true, []).RunAsync(ct);
    return 0;
});

return await root.Parse(args).InvokeAsync();

static UserDirectory HostedUsers()
{
    var config = new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("appsettings.json", optional: true);
    config.AddSixthSenseConfiguration(null);
    var options = new HostedOptions();
    config.Build().GetSection("Hosted").Bind(options);
    return new UserDirectory(Microsoft.Extensions.Options.Options.Create(options));
}
