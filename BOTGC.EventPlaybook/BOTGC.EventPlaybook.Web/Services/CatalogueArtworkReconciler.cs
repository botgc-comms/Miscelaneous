using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using BOTGC.EventPlaybook.Models;
using Microsoft.AspNetCore.WebUtilities;

namespace BOTGC.EventPlaybook.Services;

public interface ICatalogueArtworkReconciler
{
    Task<int> RecoverAllAsync(CancellationToken cancellationToken);

    Task<bool> RecoverEventAsync(string eventId, CancellationToken cancellationToken);
}

public sealed class CatalogueArtworkReconciler(
    ISharedPlaybookStateStore sharedStateStore,
    IPosterSessionStore posterSessionStore,
    TimeProvider timeProvider,
    ILogger<CatalogueArtworkReconciler> logger) : ICatalogueArtworkReconciler, IHostedService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly string[] PreferredOutputIds = ["social", "clubhouse", "a4"];

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var recovered = await RecoverAllAsync(cancellationToken);
        logger.LogInformation(
            "Catalogue artwork reconciliation recovered {RecoveredCount} event artwork reference(s).",
            recovered);
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<int> RecoverAllAsync(CancellationToken cancellationToken) =>
        RecoverAsync(null, cancellationToken);

    public async Task<bool> RecoverEventAsync(string eventId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(eventId)) return false;
        return await RecoverAsync(eventId.Trim(), cancellationToken) > 0;
    }

    private async Task<int> RecoverAsync(string? eventId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt += 1)
        {
            var document = await sharedStateStore.GetAsync(cancellationToken);
            if (document.State is not { ValueKind: JsonValueKind.Object } stateElement) return 0;

            var state = JsonNode.Parse(stateElement.GetRawText()) as JsonObject;
            var events = state?["events"] as JsonArray;
            if (state is null || events is null) return 0;

            var recoveredCount = 0;
            foreach (var eventNode in events.OfType<JsonObject>())
            {
                var candidateEventId = ReadString(eventNode, "id");
                if (string.IsNullOrWhiteSpace(candidateEventId) ||
                    (eventId is not null && !string.Equals(candidateEventId, eventId, StringComparison.Ordinal)))
                {
                    continue;
                }

                ArtworkCandidate? candidate;
                try
                {
                    var sessionDocument = await posterSessionStore.GetAsync(candidateEventId, cancellationToken);
                    candidate = sessionDocument is null
                        ? null
                        : await SelectCandidateAsync(candidateEventId, sessionDocument, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
                {
                    logger.LogWarning(
                        exception,
                        "Could not inspect saved artwork for event {EventId} during catalogue reconciliation.",
                        candidateEventId);
                    continue;
                }
                if (candidate is null || CandidateAlreadyStored(eventNode, candidate)) continue;

                eventNode["cataloguePosterThumbnail"] = candidate.Source;
                eventNode["cataloguePosterSourceOutputId"] = candidate.OutputId;
                eventNode["cataloguePosterSourceIsSquare"] = candidate.IsSquare;
                eventNode["cataloguePosterGenerationId"] = candidate.GenerationId;
                eventNode["cataloguePosterThumbnailMode"] = "cover";
                eventNode["posterUpdatedAt"] = candidate.GeneratedAt;
                eventNode["cataloguePosterRecoveredAt"] = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
                recoveredCount += 1;
            }

            if (recoveredCount == 0) return 0;

            var saveResult = await sharedStateStore.SaveAsync(
                new SaveSharedPlaybookStateRequest
                {
                    Revision = document.Revision,
                    State = JsonSerializer.SerializeToElement(state, JsonOptions)
                },
                cancellationToken);
            if (!saveResult.Conflict) return recoveredCount;
        }

        logger.LogWarning(
            "Catalogue artwork reconciliation could not save because shared state changed repeatedly for event {EventId}.",
            eventId ?? "all events");
        return 0;
    }

    private async Task<ArtworkCandidate?> SelectCandidateAsync(
        string eventId,
        PosterSessionDocument document,
        CancellationToken cancellationToken)
    {
        if (document.Session.ValueKind != JsonValueKind.Object) return null;

        var session = JsonNode.Parse(document.Session.GetRawText()) as JsonObject;
        if (session is null) return null;

        var generation = session["generationSnapshot"] as JsonObject;
        var generationId = ReadString(generation, "id");
        var generatedAt = ReadString(session, "contentUpdatedAt")
            ?? ReadString(generation, "generatedAt")
            ?? ReadString(session, "savedAt")
            ?? document.UpdatedAtUtc.ToString("O", CultureInfo.InvariantCulture);
        var concepts = CurrentConcepts(session["concepts"] as JsonArray, generationId);
        var selectedConceptId = ReadString(session, "selectedConceptId");
        var concept = concepts.FirstOrDefault(item =>
                string.Equals(ReadString(item, "id"), selectedConceptId, StringComparison.Ordinal))
            ?? concepts.FirstOrDefault();
        var workflowStep = ReadInt(session, "workflowStep");

        if (concept is not null && workflowStep <= 2)
        {
            var conceptCandidate = await CreateCandidateAsync(
                eventId,
                ReadString(concept, "artworkSource"),
                ReadString(concept, "id") ?? "concept-1",
                false,
                ReadString(concept, "generationId") ?? generationId,
                generatedAt,
                cancellationToken);
            if (conceptCandidate is not null) return conceptCandidate;
        }

        var artworkByOutput = session["artworkByOutput"] as JsonObject;
        foreach (var outputId in OrderedOutputIds(artworkByOutput, generation))
        {
            var outputCandidate = await CreateCandidateAsync(
                eventId,
                ReadString(artworkByOutput, outputId),
                outputId,
                string.Equals(outputId, "social", StringComparison.Ordinal),
                generationId,
                generatedAt,
                cancellationToken);
            if (outputCandidate is not null) return outputCandidate;
        }

        var primaryCandidate = await CreateCandidateAsync(
            eventId,
            ReadString(session, "primaryArtworkDataUrl"),
            "clubhouse",
            false,
            generationId,
            generatedAt,
            cancellationToken);
        if (primaryCandidate is not null) return primaryCandidate;

        if (concept is not null)
        {
            var conceptCandidate = await CreateCandidateAsync(
                eventId,
                ReadString(concept, "artworkSource"),
                ReadString(concept, "id") ?? "concept-1",
                false,
                ReadString(concept, "generationId") ?? generationId,
                generatedAt,
                cancellationToken);
            if (conceptCandidate is not null) return conceptCandidate;
        }

        var sourceDesign = session["sourceDesign"] as JsonObject;
        var width = ReadInt(sourceDesign, "width");
        var height = ReadInt(sourceDesign, "height");
        return await CreateCandidateAsync(
            eventId,
            ReadString(sourceDesign, "artworkSource"),
            "uploaded-design",
            width > 0 && width == height,
            generationId,
            ReadString(sourceDesign, "uploadedAt") ?? generatedAt,
            cancellationToken);
    }

    private async Task<ArtworkCandidate?> CreateCandidateAsync(
        string eventId,
        string? source,
        string outputId,
        bool isSquare,
        string? generationId,
        string generatedAt,
        CancellationToken cancellationToken)
    {
        if (!TryParseArtworkSource(source, out var key, out var storedOutputId, out var version) ||
            !string.Equals(key, eventId, StringComparison.Ordinal))
        {
            return null;
        }

        var artwork = await posterSessionStore.GetArtworkAsync(key, storedOutputId, version, cancellationToken);
        if (artwork is null) return null;
        return new ArtworkCandidate(
            source!,
            string.IsNullOrWhiteSpace(outputId) ? storedOutputId : outputId,
            isSquare,
            generationId,
            generatedAt);
    }

    private static List<JsonObject> CurrentConcepts(JsonArray? concepts, string? generationId) =>
        concepts?.OfType<JsonObject>()
            .Where(concept => !string.IsNullOrWhiteSpace(ReadString(concept, "artworkSource")))
            .Where(concept => string.IsNullOrWhiteSpace(generationId) ||
                string.IsNullOrWhiteSpace(ReadString(concept, "generationId")) ||
                string.Equals(ReadString(concept, "generationId"), generationId, StringComparison.Ordinal))
            .OrderBy(concept => ReadInt(concept, "index"))
            .ToList() ?? [];

    private static IEnumerable<string> OrderedOutputIds(JsonObject? artworkByOutput, JsonObject? generation)
    {
        if (artworkByOutput is null) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var outputId in PreferredOutputIds)
        {
            if (artworkByOutput[outputId] is not null && seen.Add(outputId)) yield return outputId;
        }

        if (generation?["selectedOutputIds"] is JsonArray selectedOutputIds)
        {
            foreach (var item in selectedOutputIds)
            {
                var outputId = item?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(outputId) && artworkByOutput[outputId] is not null && seen.Add(outputId))
                {
                    yield return outputId;
                }
            }
        }

        foreach (var property in artworkByOutput)
        {
            if (property.Value is not null && seen.Add(property.Key)) yield return property.Key;
        }
    }

    private static bool CandidateAlreadyStored(JsonObject eventNode, ArtworkCandidate candidate) =>
        string.Equals(ReadString(eventNode, "cataloguePosterThumbnail"), candidate.Source, StringComparison.Ordinal) &&
        string.Equals(ReadString(eventNode, "cataloguePosterGenerationId"), candidate.GenerationId, StringComparison.Ordinal) &&
        string.Equals(ReadString(eventNode, "cataloguePosterSourceOutputId"), candidate.OutputId, StringComparison.Ordinal);

    private static bool TryParseArtworkSource(
        string? source,
        out string key,
        out string outputId,
        out string version)
    {
        key = string.Empty;
        outputId = string.Empty;
        version = string.Empty;
        if (string.IsNullOrWhiteSpace(source) ||
            !source.StartsWith("/api/poster/artwork?", StringComparison.Ordinal) ||
            !Uri.TryCreate(new Uri("https://event-playbook.local"), source, out var parsed) ||
            !string.Equals(parsed.AbsolutePath, "/api/poster/artwork", StringComparison.Ordinal))
        {
            return false;
        }

        var query = QueryHelpers.ParseQuery(parsed.Query);
        key = query["key"].ToString();
        outputId = query["outputId"].ToString();
        version = query["version"].ToString();
        return !string.IsNullOrWhiteSpace(key) &&
            !string.IsNullOrWhiteSpace(outputId) &&
            !string.IsNullOrWhiteSpace(version);
    }

    private static string? ReadString(JsonObject? source, string propertyName) =>
        source?[propertyName] is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static int ReadInt(JsonObject? source, string propertyName)
    {
        if (source?[propertyName] is not JsonValue value) return 0;
        if (value.TryGetValue<int>(out var number)) return number;
        return value.TryGetValue<string>(out var text) && int.TryParse(text, out number) ? number : 0;
    }

    private sealed record ArtworkCandidate(
        string Source,
        string OutputId,
        bool IsSquare,
        string? GenerationId,
        string GeneratedAt);
}
