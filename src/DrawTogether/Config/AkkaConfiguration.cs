using Akka.Aspire;
using Akka.Discovery.Redis;
using Akka.Cluster.Hosting;
using Akka.Discovery.Azure;
using Akka.Discovery.Config.Hosting;
using Akka.Discovery.KubernetesApi;
using Akka.Hosting;
using Akka.IO;
using Akka.Management;
using Akka.Management.Cluster.Bootstrap;
using Akka.Persistence.Sql.Config;
using Akka.Persistence.Sql.Hosting;
using Akka.Remote.Hosting;
using DrawTogether.Actors;
using DrawTogether.Actors.Drawings;
using DrawTogether.Actors.Local;
using DrawTogether.Actors.Serialization;
using LinqToDB;

namespace DrawTogether.Config;

public static class AkkaConfiguration
{
    public static IServiceCollection ConfigureAkka(this IServiceCollection services, IConfiguration configuration,
        Action<AkkaConfigurationBuilder, IServiceProvider> additionalConfig)
    {
        var akkaSettings = BindAkkaSettings(services, configuration);

        var connectionString = configuration.GetConnectionString("DefaultConnection");
        if (connectionString is null)
            throw new Exception("DefaultConnection ConnectionString is missing");

        const string roleName = ClusterConstants.DrawStateRoleName;

        services.AddAkka(akkaSettings.ActorSystemName, (builder, provider) =>
        {
            var config = provider.GetRequiredService<IConfiguration>();
            var aspireEnabled = config.GetValue<bool>("Akka:Cluster:Enabled");

            if (aspireEnabled)
            {
                // ASPIRE PATH — plugin handles remote, cluster, management, bootstrap, discovery
                builder.WithAspireClusterBootstrap(provider,
                    configureDiscovery: (b, cfg) =>
                    {
                        var redisConn = cfg.GetConnectionString("akka-discovery");
                        if (!string.IsNullOrEmpty(redisConn))
                            b.WithRedisDiscovery(redisConn, cfg["Akka:Cluster:ServiceName"]);
                    },
                    clusterConfigure: c => c.Roles = [roleName]);

                // The plugin sets up remoting without TLS; layer the TLS settings on top.
                if (akkaSettings.TlsSettings is { Enabled: true } tls)
                {
                    builder.WithRemoteTls(tls);
                }
            }
            else
            {
                // KUBERNETES / STANDALONE PATH — existing manual configuration
                builder.ConfigureNetwork(provider);
            }

            builder
                .AddDrawingProtocolSerializer()
                .WithSqlPersistence(
                    connectionString: connectionString,
                    providerName: ProviderName.SqlServer2022,
                    databaseMapping: DatabaseMapping.SqlServer,
                    tagStorageMode: TagMode.TagTable,
                    deleteCompatibilityMode: true,
                    useWriterUuidColumn: true,
                    autoInitialize: true, journalBuilder: journalBuilder =>
                    {
                        journalBuilder.WithHealthCheck(name: "Akka.Persistence.Sql.Journal[default]");
                    }, snapshotBuilder: snapshotBuilder =>
                    {
                        snapshotBuilder.WithHealthCheck(name: "Akka.Persistence.Sql.SnapshotStore[default]");
                    })
                .AddAllDrawingsIndexActor(roleName)
                .AddDrawingSessionActor(roleName)
                .AddLocalDrawingSessionActor();

            additionalConfig(builder, provider);
        });

        return services;
    }

    public static AkkaSettings BindAkkaSettings(IServiceCollection services, IConfiguration configuration)
    {
        var akkaSettings = new AkkaSettings();
        configuration.GetSection(nameof(AkkaSettings)).Bind(akkaSettings);

        services.AddSingleton(akkaSettings);
        return akkaSettings;
    }

    public static AkkaConfigurationBuilder ConfigureNetwork(this AkkaConfigurationBuilder builder,
        IServiceProvider serviceProvider)
    {
        var settings = serviceProvider.GetRequiredService<AkkaSettings>();
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();

        // Apply TLS configuration to RemoteOptions if enabled
        if (settings.TlsSettings is { Enabled: true })
        {
            ConfigureRemoteOptionsWithTls(settings);
        }

        builder
            .WithRemoting(settings.RemoteOptions);

        if (settings.AkkaManagementOptions is { Enabled: true })
        {
            // need to delete seed-nodes so Akka.Management will take precedence
            var clusterOptions = settings.ClusterOptions;
            clusterOptions.SeedNodes = [];

            builder
                .WithClustering(clusterOptions)
                .WithAkkaManagement(setup =>
                {
                    setup.Http.HostName = settings.AkkaManagementOptions.Hostname?.ToLower();
                    setup.Http.Port = settings.AkkaManagementOptions.Port;
                    setup.Http.BindHostName = "0.0.0.0";
                    setup.Http.BindPort = settings.AkkaManagementOptions.Port;
                })
                .WithClusterBootstrap(options =>
                {
                    options.ContactPointDiscovery.ServiceName = settings.AkkaManagementOptions.ServiceName;
                    options.ContactPointDiscovery.PortName = settings.AkkaManagementOptions.PortName;
                    options.ContactPointDiscovery.RequiredContactPointsNr =
                        settings.AkkaManagementOptions.RequiredContactPointsNr;
                    options.ContactPointDiscovery.ContactWithAllContactPoints = true;
                    options.ContactPointDiscovery.StableMargin = TimeSpan.FromSeconds(5);

                    options.ContactPoint.FilterOnFallbackPort =
                        settings.AkkaManagementOptions.FilterOnFallbackPort;
                }, autoStart: true);

            switch (settings.AkkaManagementOptions.DiscoveryMethod)
            {
                case DiscoveryMethod.Kubernetes:
                    builder.WithKubernetesDiscovery();
                    break;
                case DiscoveryMethod.AwsEcsTagBased:
                    break;
                case DiscoveryMethod.AwsEc2TagBased:
                    break;
                case DiscoveryMethod.AzureTableStorage:
                {
                    var connectionString = configuration.GetConnectionString("AkkaManagementAzure");
                    if (connectionString is null)
                        throw new Exception(
                            "AkkaManagement table storage connection string [AkkaManagementAzure] is missing");

                    builder
                        .WithAzureDiscovery(options =>
                        {
                            options.ServiceName = settings.AkkaManagementOptions.ServiceName;
                            options.ConnectionString = connectionString;
                            options.HostName = settings.RemoteOptions.PublicHostName?.ToLower() ?? "localhost";
                            options.Port = settings.AkkaManagementOptions.Port;
                        })
                        .AddHocon(AzureDiscovery.DefaultConfiguration(), HoconAddMode.Append);
                    break;
                }
                case DiscoveryMethod.Config:
                {
                    builder
                        .WithConfigDiscovery(options =>
                        {
                            options.Services.Add(new Service
                            {
                                Name = settings.AkkaManagementOptions.ServiceName,
                                Endpoints =
                                [
                                    $"{settings.AkkaManagementOptions.Hostname}:{settings.AkkaManagementOptions.Port}"
                                ]
                            });
                        });
                    break;
                }
                default:
                    throw new ArgumentOutOfRangeException();
            }

            // Health checks for K8s path only — Aspire plugin adds its own
            builder
                .WithAkkaClusterReadinessCheck()
                .WithActorSystemLivenessCheck();
        }
        else
        {
            builder.WithClustering(settings.ClusterOptions);
        }

        return builder;
    }

    private static void ConfigureRemoteOptionsWithTls(AkkaSettings settings)
    {
        var remoteOptions = settings.RemoteOptions;

        // Configure SSL through RemoteOptions
        remoteOptions.EnableSsl = true;
        remoteOptions.Ssl = BuildSslOptions(settings.TlsSettings!);

        // Update seed nodes to use akka.ssl.tcp:// protocol if present
        if (settings.ClusterOptions.SeedNodes?.Length > 0)
        {
            settings.ClusterOptions.SeedNodes = settings.ClusterOptions.SeedNodes
                .Select(node => node.Replace("akka.tcp://", "akka.ssl.tcp://"))
                .ToArray();
        }
    }

    /// <summary>
    /// Turns TLS on for remoting that was configured elsewhere, such as by the Akka.Aspire plugin.
    /// The <see cref="RemoteOptions"/> passed here set only the TLS settings, so the host and port
    /// from the earlier <c>WithRemoting</c> call stay as they are.
    /// </summary>
    internal static AkkaConfigurationBuilder WithRemoteTls(this AkkaConfigurationBuilder builder,
        TlsSettings tlsSettings)
    {
        return builder.WithRemoting(new RemoteOptions { EnableSsl = true, Ssl = BuildSslOptions(tlsSettings) });
    }

    internal static SslOptions BuildSslOptions(TlsSettings tlsSettings)
    {
        var ssl = new SslOptions { SuppressValidation = !tlsSettings.ValidateCertificates };

        if (Directory.Exists(tlsSettings.CertificatePath))
        {
            // A folder rotates: the node picks the newest usable certificate in it, with no restart.
            ssl.CertificateSource = TlsCertificateSource.FromFolder(tlsSettings.CertificatePath,
                string.IsNullOrEmpty(tlsSettings.CertificatePassword) ? null : tlsSettings.CertificatePassword);
        }
        else
        {
            // A single file loads once at startup, as before.
            ssl.X509Certificate = tlsSettings.LoadCertificate()
                ?? throw new InvalidOperationException("TLS is enabled but no certificate could be loaded");
        }

        return ssl;
    }
}
