using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Hosting.TestKit;
using Akka.IO;
using Akka.Remote.Hosting;
using Akka.Remote.Transport.DotNetty;
using DrawTogether.Config;
using FluentAssertions;

namespace DrawTogether.Tests.Configuration;

/// <summary>
/// Akka.Remote TLS with <see cref="TlsSettings.CertificatePath"/> naming a folder, which lets
/// nodes pick up a renewed certificate without a restart.
/// </summary>
public sealed class TlsCertificateFolderSpecs : TestKit
{
    private const string CertificatePassword = "Test123!";

    private static readonly string TestCertificate =
        Path.Combine(AppContext.BaseDirectory, "certs", "akka-node.pfx");

    private readonly string _certificateFolder = CreateCertificateFolder();

    private TlsSettings FolderTls => new()
    {
        Enabled = true,
        CertificatePath = _certificateFolder,
        CertificatePassword = CertificatePassword,
        ValidateCertificates = false
    };

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        // The same layering as the Aspire path: remoting is configured first (by the Akka.Aspire
        // plugin there), then WithRemoteTls adds TLS on top.
        builder
            .WithRemoting(new RemoteOptions { HostName = "127.0.0.1", Port = 0 })
            .WithRemoteTls(FolderTls);
    }

    [Fact]
    public void A_folder_should_use_a_certificate_source()
    {
        var ssl = AkkaConfiguration.BuildSslOptions(FolderTls);

        ssl.CertificateSource.Should().NotBeNull();
        ssl.X509Certificate.Should().BeNull();
        ssl.SuppressValidation.Should().BeTrue();
    }

    [Fact]
    public void A_single_file_should_load_one_certificate()
    {
        var ssl = AkkaConfiguration.BuildSslOptions(new TlsSettings
        {
            Enabled = true,
            CertificatePath = TestCertificate,
            CertificatePassword = CertificatePassword,
            ValidateCertificates = true
        });

        using var certificate = ssl.X509Certificate;
        certificate.Should().NotBeNull();
        certificate!.HasPrivateKey.Should().BeTrue();
        ssl.CertificateSource.Should().BeNull();
        ssl.SuppressValidation.Should().BeFalse();
    }

    [Fact]
    public void WithRemoteTls_should_keep_the_host_from_the_earlier_remoting_call()
    {
        var address = ((ExtendedActorSystem)Sys).Provider.DefaultAddress;

        address.Protocol.Should().Be("akka.ssl.tcp");
        address.Host.Should().Be("127.0.0.1");
        address.Port.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Nodes_should_talk_over_mutual_TLS_with_certificates_from_a_folder()
    {
        // A second node with its own folder source. Mutual TLS is on (the default), so the
        // handshake only succeeds if the certificate allows client as well as server authentication.
        var config = ConfigurationFactory.ParseString("""
            akka.actor.provider = remote
            akka.remote.dot-netty.tcp {
                hostname = 127.0.0.1
                port = 0
                enable-ssl = true
            }
            """);
        var ssl = DotNettySslSetup.FromSource(
            TlsCertificateSource.FromFolder(_certificateFolder, CertificatePassword),
            suppressValidation: true,
            requireMutualAuthentication: true,
            validateCertificateHostname: false,
            customValidator: null);

        var peer = ActorSystem.Create("tls-peer", BootstrapSetup.Create().WithConfig(config).And(ssl));
        try
        {
            var address = ((ExtendedActorSystem)Sys).Provider.DefaultAddress;
            var testActorPath = new RootActorPath(address) / TestActor.Path.Elements;

            peer.ActorSelection(testActorPath).Tell("hello over TLS");

            await ExpectMsgAsync("hello over TLS", TimeSpan.FromSeconds(10),
                cancellationToken: TestContext.Current.CancellationToken);
        }
        finally
        {
            await peer.Terminate();
        }
    }

    protected override async Task AfterAllAsync()
    {
        await base.AfterAllAsync();
        try
        {
            Directory.Delete(_certificateFolder, recursive: true);
        }
        catch (IOException)
        {
            // A file can still be open briefly on Windows; the OS cleans the temp folder later.
        }
    }

    private static string CreateCertificateFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"drawtogether-tls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        File.Copy(TestCertificate, Path.Combine(folder, "akka-node.pfx"));
        return folder;
    }
}
