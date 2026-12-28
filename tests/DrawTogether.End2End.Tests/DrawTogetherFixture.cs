using Aspire.Hosting;
using Aspire.Hosting.Testing;

namespace DrawTogether.End2End.Tests;

public class DrawTogetherFixture : IAsyncLifetime
{
    private DistributedApplication? _app;
    
    public DistributedApplication App => _app ?? throw new InvalidOperationException("Application not initialized");
    
    public async ValueTask InitializeAsync()
    {
        var builder = await DistributedApplicationTestingBuilder.CreateAsync<Projects.DrawTogether_AppHost>([
            "DrawTogether:UseVolumes=false",
            "DrawTogether:UseAkkaManagement=false",
            "DrawTogether:Replicas=1",
            "DrawTogether:AllowAnonymousAccess=false"  // Require authentication for tests
        ]);

        _app = await builder.BuildAsync();
        
        // Cold CI runners must pull the SQL Server image (~1.6GB) and wait for SQL
        // to initialize before health checks pass; a 1-minute budget is too tight
        // and causes flaky TaskCanceledException failures in the AppHost fixture.
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        await _app.StartAsync(cts.Token);
        
        // Wait for the DrawTogether web app to be ready
        await _app.ResourceNotifications.WaitForResourceHealthyAsync("DrawTogether", cts.Token);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }
    
    // Get the endpoint for the DrawTogether web app
    public Uri GetDrawTogetherEndpoint()
    {
        if (_app == null)
            throw new InvalidOperationException("Application not initialized");
            
        // Get the endpoint URL using Aspire API
        var endpoint = _app.GetEndpoint("DrawTogether");
        if (endpoint == null)
            throw new InvalidOperationException("Endpoint not found for DrawTogether resource");
            
        return endpoint;
    }
}

// Define a collection fixture for sharing the DrawTogetherFixture
[CollectionDefinition("DrawTogether")]
public class DrawTogetherCollection : ICollectionFixture<DrawTogetherFixture>
{
    // This class has no code, and is never created. Its purpose is to be 
    // the place to apply [CollectionDefinition] and all the ICollectionFixture<> interfaces.
}