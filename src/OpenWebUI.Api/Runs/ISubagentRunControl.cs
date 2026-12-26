namespace OpenWebUI.Api.Runs;

/// <summary>
/// Runtime-control seam shared by lifecycle services and tests: cancellation,
/// in-process pause gates and queueing without exposing dispatcher internals.
/// </summary>
public interface ISubagentRunControl
{
    /// <summary>Requests graceful cancellation of a running run.</summary>
    bool TryStop(string runId);

    /// <summary>Marks the in-process pause gate for a running run.</summary>
    void Pause(string runId);

    /// <summary>Releases the in-process pause gate for a running run.</summary>
    void Resume(string runId);

    /// <summary>Enqueues a persisted queued run.</summary>
    bool Enqueue(string runId);
}

/// <summary>Production adapter over the dispatcher and pause gates.</summary>
public sealed class SubagentRunControl(
    ChatRunDispatcher dispatcher,
    ChatRunPauses pauses) : ISubagentRunControl
{
    /// <inheritdoc />
    public bool TryStop(string runId) => dispatcher.TryStop(runId);

    /// <inheritdoc />
    public void Pause(string runId) => pauses.Pause(runId);

    /// <inheritdoc />
    public void Resume(string runId) => pauses.Resume(runId);

    /// <inheritdoc />
    public bool Enqueue(string runId) => dispatcher.Enqueue(runId);
}
