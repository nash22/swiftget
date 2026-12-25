using System.Text.Json.Serialization;

namespace SwiftGet.Core.Models;

/// <summary>What happens when a queue has downloaded its files. Stored by name; only add to the end.</summary>
public enum QueueEndAction { Nothing, ExitApp, Sleep, Hibernate, ShutDown }

/// <summary>
/// A queue: files that wait in it start when the queue is started (by hand or by its schedule),
/// at most <see cref="MaxConcurrent"/> at a time (0 = the global setting).
/// </summary>
public sealed class DownloadQueue
{
    public const string MainId = "main";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public int MaxConcurrent { get; set; }

    public bool ScheduleEnabled { get; set; }
    /// <summary>Time of day to start, e.g. 02:00.</summary>
    public TimeSpan? StartAt { get; set; }
    /// <summary>Time of day to stop; null = run until the queue is empty.</summary>
    public TimeSpan? StopAt { get; set; }
    /// <summary>Days the schedule applies; empty = every day.</summary>
    public List<DayOfWeek> Days { get; set; } = new();

    public QueueEndAction WhenDone { get; set; }
    /// <summary>A file or program to open when the queue is done; empty = none.</summary>
    public string OpenWhenDone { get; set; } = "";
    /// <summary>Files it finished since it was started. Stopping an untouched queue must not shut the PC down.</summary>
    [JsonIgnore] public int DoneThisRun { get; set; }

    /// <summary>Whether the queue was running when the app last closed. Not restored on start (like IDM).</summary>
    public bool Running { get; set; }

    [JsonIgnore] public DateOnly? LastStartFired { get; set; }
    [JsonIgnore] public DateOnly? LastStopFired { get; set; }

    public bool AppliesOn(DayOfWeek day) => Days.Count == 0 || Days.Contains(day);
}
