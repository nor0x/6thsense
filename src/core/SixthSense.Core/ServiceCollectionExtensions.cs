using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SixthSense.Core.AI;
using SixthSense.Core.Answering;
using SixthSense.Core.Connectors;
using SixthSense.Core.Gateway;
using SixthSense.Core.Ingest;
using SixthSense.Core.Retrieval;
using SixthSense.Core.Storage;
using SixthSense.Core.Topics;

namespace SixthSense.Core;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSixthSenseCore(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<StorageOptions>(configuration.GetSection("Storage"));
        services.Configure<AiOptions>(configuration.GetSection("Ai"));
        services.Configure<ActivityOptions>(configuration.GetSection("Activity"));

        services.AddSingleton<KnowledgeFileRegistry>();
        services.AddSingleton(sp => AiServices.Create(sp.GetRequiredService<IOptions<AiOptions>>(), sp.GetRequiredService<ILogger<AiServices>>(),
            local: !string.IsNullOrEmpty(sp.GetRequiredService<IOptions<StorageOptions>>().Value.LocalFile)));
        services.AddSingleton<MarkdownChunker>();
        services.AddSingleton<TopicService>();
        services.AddSingleton<PlacementService>();
        services.AddSingleton<IngestPipeline>();
        services.AddSingleton<IngestQueue>();
        services.AddHostedService<IngestWorker>();
        services.AddSingleton<FileImportService>();
        services.AddSingleton<HybridRetriever>();
        services.AddSingleton<AnswerService>();

        // Connected services. The host registers an ISecretProtector (connection tokens are encrypted at rest).
        services.Configure<ConnectorOptions>(configuration.GetSection("Connectors"));
        services.TryAddSingleton(_ => new ConnectorHttp());
        services.AddSingleton<ConnectionStore>();
        services.AddSingleton<IConnector, MicrosoftGraphConnector>();
        services.AddSingleton<ConnectorService>();

        // MCP servers users add to their gateway (the host runs the connections, see McpGateway).
        services.Configure<GatewayOptions>(configuration.GetSection("Gateway"));
        services.AddSingleton<McpServerStore>();
        return services;
    }
}
