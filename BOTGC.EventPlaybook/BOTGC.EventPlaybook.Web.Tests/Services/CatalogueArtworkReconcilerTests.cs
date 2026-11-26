using System.Text.Json;
using BOTGC.EventPlaybook.Models;
using BOTGC.EventPlaybook.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BOTGC.EventPlaybook.Web.Tests.Services;

public sealed class CatalogueArtworkReconcilerTests : IDisposable
{
    private readonly string _contentRoot = Path.Combine(
        Path.GetTempPath(),
        $"event-playbook-catalogue-recovery-tests-{Guid.NewGuid():N}");

    [Fact]
    public async Task StartupRecoveryRestoresTheSelectedLatestConceptToSharedCatalogueState()
    {
        var store = new PrototypePersistenceStore(new TestWebHostEnvironment(_contentRoot));
        var sharedStore = (ISharedPlaybookStateStore)store;
        var posterStore = (IPosterSessionStore)store;
        const string eventId = "event-1";
        const string generationId = "latest-generation";

        await sharedStore.SaveAsync(
            new SaveSharedPlaybookStateRequest
            {
                Revision = 0,
                State = JsonSerializer.SerializeToElement(new
                {
                    events = new[]
                    {
                        new
                        {
                            id = eventId,
                            name = "Recover me",
                            cataloguePosterThumbnail = "/api/poster/artwork?key=event-1&outputId=concept-1&version=deleted-old-version",
                            cataloguePosterGenerationId = "old-generation"
                        }
                    }
                })
            },
            CancellationToken.None);

        await using var artworkStream = new MemoryStream([1, 2, 3, 4]);
        var artwork = await posterStore.SaveArtworkAsync(
            eventId,
            "concept-2",
            artworkStream,
            "image/png",
            1024,
            CancellationToken.None);
        var source = $"/api/poster/artwork?key={eventId}&outputId=concept-2&version={artwork.Version}";
        await posterStore.SaveAsync(
            eventId,
            0,
            JsonSerializer.SerializeToElement(new
            {
                workflowStep = 2,
                contentUpdatedAt = "2026-11-26T10:30:00Z",
                selectedConceptId = "concept-2",
                generationSnapshot = new { id = generationId, generatedAt = "2026-11-26T10:29:00Z" },
                concepts = new[]
                {
                    new
                    {
                        id = "concept-2",
                        index = 1,
                        generationId,
                        artworkSource = source
                    }
                }
            }),
            CancellationToken.None);

        var reconciler = new CatalogueArtworkReconciler(
            sharedStore,
            posterStore,
            TimeProvider.System,
            NullLogger<CatalogueArtworkReconciler>.Instance);

        var recovered = await reconciler.RecoverAllAsync(CancellationToken.None);

        Assert.Equal(1, recovered);
        var shared = await sharedStore.GetAsync(CancellationToken.None);
        var eventState = shared.State!.Value.GetProperty("events")[0];
        Assert.Equal(source, eventState.GetProperty("cataloguePosterThumbnail").GetString());
        Assert.Equal("concept-2", eventState.GetProperty("cataloguePosterSourceOutputId").GetString());
        Assert.Equal(generationId, eventState.GetProperty("cataloguePosterGenerationId").GetString());
        Assert.Equal("cover", eventState.GetProperty("cataloguePosterThumbnailMode").GetString());
    }

    [Fact]
    public async Task RecoveryUsesTheFirstReadyConceptWhenNoSelectionWasRecorded()
    {
        var store = new PrototypePersistenceStore(new TestWebHostEnvironment(_contentRoot));
        var sharedStore = (ISharedPlaybookStateStore)store;
        var posterStore = (IPosterSessionStore)store;
        const string eventId = "event-2";
        const string generationId = "generation-2";
        await sharedStore.SaveAsync(
            new SaveSharedPlaybookStateRequest
            {
                Revision = 0,
                State = JsonSerializer.SerializeToElement(new { events = new[] { new { id = eventId, name = "No selection" } } })
            },
            CancellationToken.None);

        await using var artworkStream = new MemoryStream([5, 6, 7, 8]);
        var artwork = await posterStore.SaveArtworkAsync(
            eventId,
            "concept-1",
            artworkStream,
            "image/png",
            1024,
            CancellationToken.None);
        var source = $"/api/poster/artwork?key={eventId}&outputId=concept-1&version={artwork.Version}";
        await posterStore.SaveAsync(
            eventId,
            0,
            JsonSerializer.SerializeToElement(new
            {
                workflowStep = 2,
                generationSnapshot = new { id = generationId },
                concepts = new[]
                {
                    new { id = "concept-1", index = 0, generationId, artworkSource = source }
                }
            }),
            CancellationToken.None);

        var reconciler = new CatalogueArtworkReconciler(
            sharedStore,
            posterStore,
            TimeProvider.System,
            NullLogger<CatalogueArtworkReconciler>.Instance);

        Assert.True(await reconciler.RecoverEventAsync(eventId, CancellationToken.None));
        var shared = await sharedStore.GetAsync(CancellationToken.None);
        Assert.Equal(source, shared.State!.Value.GetProperty("events")[0].GetProperty("cataloguePosterThumbnail").GetString());
    }

    public void Dispose()
    {
        if (!Directory.Exists(_contentRoot)) return;
        var resolved = Path.GetFullPath(_contentRoot);
        if (!resolved.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(resolved).StartsWith("event-playbook-catalogue-recovery-tests-", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Unexpected test cleanup path: {resolved}");
        }
        Directory.Delete(resolved, recursive: true);
    }

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "BOTGC.EventPlaybook.Web.Tests";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = Path.Combine(contentRootPath, "wwwroot");
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
