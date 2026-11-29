namespace DoctorDudu.Domain;

/// <summary>
/// How a fact was (or was not) obtained. These are deliberately distinct:
/// "absent" is a real observation of absence, whereas "unsupported", "denied",
/// "stale", "ambiguous" and "parse error" mean we do not know.
/// </summary>
public enum ObservationStatus
{
    Observed,
    Absent,
    Unsupported,
    Denied,
    Stale,
    Ambiguous,
    ParseError,
}

public static class ObservationStatusText
{
    public static string Describe(ObservationStatus status) => status switch
    {
        ObservationStatus.Observed => "Observed",
        ObservationStatus.Absent => "Not present on the device",
        ObservationStatus.Unsupported => "Not supported by this device",
        ObservationStatus.Denied => "The device refused this read",
        ObservationStatus.Stale => "Read did not finish - try Rescan",
        ObservationStatus.Ambiguous => "Ambiguous - cannot tell absent from empty",
        ObservationStatus.ParseError => "Unreadable output",
        _ => "Unknown",
    };

    public static bool IsKnown(ObservationStatus status) =>
        status is ObservationStatus.Observed or ObservationStatus.Absent;
}

/// <summary>A single fact with provenance, timestamp and status. Value is null unless observed.</summary>
public sealed record Observation<T>(
    string Key,
    ObservationStatus Status,
    T? Value,
    string Source,
    DateTimeOffset ObservedAt,
    string? Unit = null,
    string? Note = null)
{
    public static Observation<T> Of(string key, T value, string source, DateTimeOffset at, string? unit = null) =>
        new(key, ObservationStatus.Observed, value, source, at, unit);

    public static Observation<T> Missing(string key, ObservationStatus status, string source, DateTimeOffset at, string? note = null) =>
        status == ObservationStatus.Observed
            ? throw new ArgumentException("Use Of() for observed values.", nameof(status))
            : new(key, status, default, source, at, null, note);
}
