using TACTLib.Client;

namespace TACTLib.Helpers;

/// <summary>
/// Reports the progress of one stage of loading to an <see cref="IProgress{T}"/>: 0% when it starts, then each whole percentage it goes up by.
/// It can be reported from more than one thread; the reports are made one at a time, and never go down.
/// </summary>
internal sealed class StageProgress
{
    private readonly IProgress<ProgressInfo> m_progress;
    private readonly ProgressStage m_stage;
    private readonly string m_message;
    private readonly Lock m_lock = new();
    private long m_done;
    private int m_lastPercent;

    private StageProgress(IProgress<ProgressInfo> progress, ProgressStage stage, string message)
    {
        m_progress = progress;
        m_stage = stage;
        m_message = message;
    }

    /// <summary>
    /// Reports that a stage started (0%).
    /// </summary>
    /// <returns>The stage's progress, or <see langword="null"/> if <paramref name="progress"/> is <see langword="null"/>.</returns>
    public static StageProgress? Start(IProgress<ProgressInfo>? progress, ProgressStage stage, string message)
    {
        if (progress == null) return null;

        progress.Report(new ProgressInfo(0, message, stage));
        return new StageProgress(progress, stage, message);
    }

    /// <summary>
    /// Reports that <paramref name="done"/> of <paramref name="total"/> items are done.
    /// </summary>
    public void Report(long done, long total)
    {
        var percent = total <= 0 ? 100 : (int)Math.Clamp(done * 100 / total, 0, 100);

        // read without the lock first, so the many calls that do not go up a percentage are cheap
        if (percent <= Volatile.Read(ref m_lastPercent)) return;

        lock (m_lock)
        {
            if (percent <= m_lastPercent) return;
            m_lastPercent = percent;
            m_progress.Report(new ProgressInfo(percent, m_message, m_stage));
        }
    }

    /// <summary>
    /// Reports that one more item, of <paramref name="total"/>, is done. For items that are done on more than one thread.
    /// </summary>
    public void Increment(long total) => Report(Interlocked.Increment(ref m_done), total);

    /// <summary>
    /// Reports that the stage is done (100%).
    /// </summary>
    public void Complete() => Report(1, 1);
}
