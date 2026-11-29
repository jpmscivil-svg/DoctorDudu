using DoctorDudu.Android.Read;
using DoctorDudu.Transport.Adb;

namespace DoctorDudu.Simulation;

public sealed record LoggedCommand(DateTimeOffset At, string TemplateId, string Text);

/// <summary>Records every command sent to a simulated device. Simulated devices cannot be changed.</summary>
public sealed class CommandLog
{
    private readonly List<LoggedCommand> _entries = [];
    private readonly object _gate = new();

    public IReadOnlyList<LoggedCommand> Entries { get { lock (_gate) return [.. _entries]; } }
    public int DeniedCount { get; private set; }

    internal void Add(LoggedCommand c) { lock (_gate) _entries.Add(c); }
    internal void Denied() { lock (_gate) DeniedCount++; }
}

/// <summary>
/// Answers registered reads from a synthetic device. Every command is re-checked against the read
/// registry; anything else is refused and counted. There is no code path that changes device state.
/// </summary>
public sealed class SimulatedReadExecutor(SimulatedDevice device, CommandLog log, TimeProvider clock) : IReadExecutor
{
    public Task<ReadOutput> ExecuteAsync(ShellCommand command, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ReadRequest request;
        try
        {
            request = ReadRegistry.Recognise(command);
        }
        catch (ReadDeniedException)
        {
            log.Denied();
            throw;
        }
        log.Add(new LoggedCommand(clock.GetUtcNow(), command.TemplateId, command.Text));
        return Task.FromResult(SyntheticOutput.Render(device, request));
    }
}
