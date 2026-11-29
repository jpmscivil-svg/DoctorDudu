using System.Text.Json;
using System.Text.Json.Serialization;
using DoctorDudu.Domain;

namespace DoctorDudu.Knowledge;

/// <summary>The offline, deterministic catalogue. Loaded from an embedded resource; no network.</summary>
public sealed class Catalogue
{
    public const string SeedSourceName = "Doctor Dudu G1 seed (synthetic)";
    public const string SeedLicence = "Doctor Dudu - all rights reserved";
    public const string SeedProvenance = "Written for the G1 simulation build. Not verified on any real device.";

    private readonly Dictionary<string, CatalogueEntry> _entries;

    public string Version { get; }
    public string Notice { get; }
    public IReadOnlyCollection<CatalogueEntry> Entries => _entries.Values;

    private Catalogue(string version, string notice, IEnumerable<CatalogueEntry> entries)
    {
        Version = version;
        Notice = notice;
        _entries = new Dictionary<string, CatalogueEntry>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!PackageId.IsValid(e.PackageId)) throw new InvalidDataException($"Invalid package id in catalogue: {e.PackageId}");
            if (!_entries.TryAdd(e.PackageId, e)) throw new InvalidDataException($"Duplicate catalogue entry: {e.PackageId}");
        }
        ValidateEdges();
        // Both directions of every edge (DD-115): an entry's own neededBy, and every entry that lists it in dependsOn,
        // including edges to packages the catalogue has no entry for (so nothing mirrors them).
        _dependents = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Add(string target, string dependent)
        {
            if (!_dependents.TryGetValue(target, out var set)) _dependents[target] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(dependent);
        }
        foreach (var e in _entries.Values)
        {
            foreach (var d in e.DependsOn) Add(d.PackageId, e.PackageId);
            foreach (var n in e.NeededBy) Add(e.PackageId, n.PackageId);
        }
    }

    private readonly Dictionary<string, HashSet<string>> _dependents;

    public CatalogueEntry? Find(string packageId) => _entries.GetValueOrDefault(packageId);

    /// <summary>Every package the catalogue says needs <paramref name="packageId"/>, from either side of the edge.</summary>
    public IReadOnlyCollection<string> DependentsOf(string packageId) =>
        _dependents.TryGetValue(packageId, out var set) ? set : (IReadOnlyCollection<string>)Array.Empty<string>();

    private Dictionary<string, DeviceProfile> _devices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The profile for a box model (e.g. "MIBOX4"), if Doctor Dudu has one.</summary>
    public DeviceProfile? FindDevice(string? model) => model is null ? null : _devices.GetValueOrDefault(model);

    /// <summary>The synthetic G1 seed, used only for the simulated demo boxes.</summary>
    public static Catalogue LoadEmbeddedSeed() => LoadEmbedded("DoctorDudu.Knowledge.catalogue.g1.json");

    /// <summary>The real knowledge catalogue used in live mode. Every claim carries its source, licence and scope.</summary>
    public static Catalogue LoadEmbeddedKnowledge() => LoadEmbedded("DoctorDudu.Knowledge.catalogue.v1.json");

    private static Catalogue LoadEmbedded(string name)
    {
        using var stream = typeof(Catalogue).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidDataException("Embedded catalogue missing: " + name);
        return Load(stream);
    }

    public static Catalogue Load(Stream json)
    {
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = false, ReadCommentHandling = JsonCommentHandling.Disallow };
        options.Converters.Add(new JsonStringEnumConverter());
        var file = JsonSerializer.Deserialize<CatalogueFile>(json, options) ?? throw new InvalidDataException("Empty catalogue.");
        var catalogue = new Catalogue(file.CatalogueVersion, file.Notice, file.Entries.Select(ToEntry));
        foreach (var dev in file.Devices ?? [])
            catalogue._devices[dev.Model] = new DeviceProfile(dev.Model, dev.Name,
                dev.NewestKnown is { } n ? new FirmwareRelease(n.Name, n.Android, n.SecurityPatch, n.Fingerprint) : null,
                (dev.FirmwareNotes ?? []).Select(Note).ToList(), (dev.ConnectionNotes ?? []).Select(Note).ToList());
        return catalogue;
    }

    private void ValidateEdges()
    {
        // Every edge must be mirrored, so dependencies can be explained from either side.
        foreach (var e in _entries.Values)
        {
            foreach (var d in e.DependsOn)
            {
                if (_entries.TryGetValue(d.PackageId, out var target) && !target.NeededBy.Any(n => n.PackageId == e.PackageId))
                    throw new InvalidDataException($"Edge {e.PackageId} -> {d.PackageId} is not mirrored in neededBy.");
            }
        }
    }

    private static CatalogueEntry ToEntry(EntryDto d) => new(
        d.PackageId, d.Label, d.Purpose, d.WhatYouLose, d.Risk, d.Protected,
        d.DependsOn.Select(x => new DependencyEdge(x.PackageId, x.Reason, d.Evidence.FirstOrDefault()?.Provenance ?? SeedProvenance)).ToList(),
        d.NeededBy.Select(x => new DependencyEdge(x.PackageId, x.Reason, d.Evidence.FirstOrDefault()?.Provenance ?? SeedProvenance)).ToList(),
        d.Evidence.Select(x => new EvidenceItem(x.Id, x.Claim, x.AppliesToModel, x.AppliesToBuild,
            x.Source ?? SeedSourceName, x.Url, x.Revision, x.Licence ?? SeedLicence, x.Provenance ?? SeedProvenance)).ToList());

    private sealed record CatalogueFile(
        [property: JsonPropertyName("catalogueVersion")] string CatalogueVersion,
        [property: JsonPropertyName("notice")] string Notice,
        [property: JsonPropertyName("entries")] List<EntryDto> Entries,
        [property: JsonPropertyName("devices")] List<DeviceDto>? Devices = null);

    private sealed record DeviceDto(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("newestKnown")] ReleaseDto? NewestKnown,
        [property: JsonPropertyName("firmwareNotes")] List<NoteDto>? FirmwareNotes,
        [property: JsonPropertyName("connectionNotes")] List<NoteDto>? ConnectionNotes);

    private sealed record ReleaseDto(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("android")] string Android,
        [property: JsonPropertyName("securityPatch")] string SecurityPatch,
        [property: JsonPropertyName("fingerprint")] string Fingerprint);

    private sealed record NoteDto(
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("url")] string? Url,
        [property: JsonPropertyName("licence")] string Licence);

    private static DeviceNote Note(NoteDto n) => new(n.Text, n.Source, n.Url, n.Licence);

    private sealed record EntryDto(
        [property: JsonPropertyName("packageId")] string PackageId,
        [property: JsonPropertyName("label")] string Label,
        [property: JsonPropertyName("purpose")] string Purpose,
        [property: JsonPropertyName("whatYouLose")] string WhatYouLose,
        [property: JsonPropertyName("risk")] RiskTier Risk,
        [property: JsonPropertyName("protected")] bool Protected,
        [property: JsonPropertyName("dependsOn")] List<EdgeDto> DependsOn,
        [property: JsonPropertyName("neededBy")] List<EdgeDto> NeededBy,
        [property: JsonPropertyName("evidence")] List<EvidenceDto> Evidence);

    private sealed record EdgeDto(
        [property: JsonPropertyName("packageId")] string PackageId,
        [property: JsonPropertyName("reason")] string Reason);

    private sealed record EvidenceDto(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("claim")] string Claim,
        [property: JsonPropertyName("appliesToModel")] string? AppliesToModel,
        [property: JsonPropertyName("appliesToBuild")] string? AppliesToBuild,
        [property: JsonPropertyName("source")] string? Source = null,
        [property: JsonPropertyName("url")] string? Url = null,
        [property: JsonPropertyName("revision")] string? Revision = null,
        [property: JsonPropertyName("licence")] string? Licence = null,
        [property: JsonPropertyName("provenance")] string? Provenance = null);
}
