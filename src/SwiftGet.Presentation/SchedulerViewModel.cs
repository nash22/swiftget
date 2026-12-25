using System.Collections.ObjectModel;
using SwiftGet.Core;
using SwiftGet.Core.Models;

namespace SwiftGet.Presentation;

public sealed class DayViewModel(DayOfWeek day, bool on) : ObservableObject
{
    private bool _on = on;
    public DayOfWeek Day { get; } = day;
    public string Name { get; } = day.ToString()[..3];
    public bool On { get => _on; set => Set(ref _on, value); }
}

/// <summary>The Scheduler: queues on the left, the selected queue's schedule and files on the right.</summary>
public sealed class SchedulerViewModel : ObservableObject
{
    private readonly DownloadManager _mgr;
    private DownloadQueue? _selected;
    private string _name = "";
    private bool _scheduleOn, _stopOn;
    private TimeSpan _startAt = new(2, 0, 0), _stopAt = new(7, 0, 0);
    private double _maxConcurrent;

    public SchedulerViewModel(DownloadManager mgr)
    {
        _mgr = mgr;
        foreach (var q in mgr.Queues) Queues.Add(new QueueOption(q.Id, q.Name));
        NewQueueCommand = new RelayCommand(NewQueue);
        DeleteQueueCommand = new RelayCommand(DeleteQueue, () => _selected is { Id: not DownloadQueue.MainId });
        StartNowCommand = new RelayCommand(() => { if (_selected is { } q) { ApplyToQueue(); _mgr.StartQueue(q.Id); Raise(nameof(RunningText)); } });
        StopNowCommand = new RelayCommand(() => { if (_selected is { } q) { _mgr.StopQueue(q.Id); Raise(nameof(RunningText)); } });
        SelectedQueue = Queues.FirstOrDefault();
    }

    public ObservableCollection<QueueOption> Queues { get; } = new();
    public ObservableCollection<DayViewModel> Days { get; } = new();
    public ObservableCollection<string> Files { get; } = new();

    public RelayCommand NewQueueCommand { get; }
    public RelayCommand DeleteQueueCommand { get; }
    public RelayCommand StartNowCommand { get; }
    public RelayCommand StopNowCommand { get; }

    private QueueOption? _selectedOption;
    public QueueOption? SelectedQueue
    {
        get => _selectedOption;
        set
        {
            if (_selectedOption == value) return;
            ApplyToQueue();
            _selectedOption = value;
            _selected = value is null ? null : _mgr.GetQueue(value.Id);
            Load();
            Raise();
            DeleteQueueCommand.Refresh();
        }
    }

    public string Name { get => _name; set => Set(ref _name, value); }
    public bool ScheduleEnabled { get => _scheduleOn; set { if (Set(ref _scheduleOn, value)) Raise(nameof(StopTimeEnabled)); } }
    public TimeSpan StartAt { get => _startAt; set => Set(ref _startAt, value); }
    public bool StopEnabled { get => _stopOn; set { if (Set(ref _stopOn, value)) Raise(nameof(StopTimeEnabled)); } }
    public bool StopTimeEnabled => ScheduleEnabled && StopEnabled;
    public TimeSpan StopAt { get => _stopAt; set => Set(ref _stopAt, value); }
    /// <summary>0 = use the global setting.</summary>
    public double MaxConcurrent { get => _maxConcurrent; set => SetNumber(ref _maxConcurrent, value, 0, 20); }
    public IReadOnlyList<string> WhenDoneNames { get; } = ["Do nothing", "Exit SwiftGet", "Put the PC to sleep", "Hibernate", "Shut down the PC"];
    private int _whenDone;
    /// <summary>In the order of <see cref="QueueEndAction"/>.</summary>
    public int WhenDoneIndex { get => _whenDone; set => Set(ref _whenDone, Math.Clamp(value, 0, WhenDoneNames.Count - 1)); }
    private string _openWhenDone = "";
    public string OpenWhenDone { get => _openWhenDone; set => Set(ref _openWhenDone, value); }

    public string RunningText => _selected?.Running == true ? "This queue is running." : "This queue is stopped.";

    private void Load()
    {
        Days.Clear();
        Files.Clear();
        var q = _selected;
        if (q is null) return;
        Name = q.Name;
        ScheduleEnabled = q.ScheduleEnabled;
        StartAt = q.StartAt ?? new TimeSpan(2, 0, 0);
        StopEnabled = q.StopAt is not null;
        StopAt = q.StopAt ?? new TimeSpan(7, 0, 0);
        MaxConcurrent = q.MaxConcurrent;
        WhenDoneIndex = (int)q.WhenDone;
        OpenWhenDone = q.OpenWhenDone;
        // Monday first, like the Windows calendar in most regions.
        foreach (var d in new[] { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
                                  DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday })
            Days.Add(new DayViewModel(d, q.Days.Count == 0 || q.Days.Contains(d)));
        foreach (var i in _mgr.Items.Where(i => i.QueueId == q.Id && !i.IsFinished))
            Files.Add(string.IsNullOrEmpty(i.FileName) ? i.Url : i.FileName);
        Raise(nameof(RunningText));
    }

    /// <summary>Writes the fields back into the selected queue.</summary>
    public void ApplyToQueue()
    {
        var q = _selected;
        if (q is null) return;
        q.Name = string.IsNullOrWhiteSpace(Name) ? q.Name : Name.Trim();
        q.ScheduleEnabled = ScheduleEnabled;
        q.StartAt = StartAt;
        q.StopAt = StopEnabled ? StopAt : null;
        q.MaxConcurrent = (int)MaxConcurrent;
        q.WhenDone = (QueueEndAction)WhenDoneIndex;
        q.OpenWhenDone = OpenWhenDone.Trim().Trim('"');
        var days = Days.Where(d => d.On).Select(d => d.Day).ToList();
        q.Days = days.Count == 7 ? new() : days;
        var opt = Queues.FirstOrDefault(o => o.Id == q.Id);
        if (opt is not null && opt.Name != q.Name)
        {
            var i = Queues.IndexOf(opt);
            var renamed = opt with { Name = q.Name };
            _selectedOption = renamed;
            Queues[i] = renamed;
            Raise(nameof(SelectedQueue)); // replacing the row cleared the list's selection
        }
        _mgr.UpdateQueue(q);
    }

    private void NewQueue()
    {
        ApplyToQueue();
        var q = _mgr.AddQueue($"Queue {Queues.Count + 1}");
        var opt = new QueueOption(q.Id, q.Name);
        Queues.Add(opt);
        SelectedQueue = opt;
    }

    private void DeleteQueue()
    {
        if (_selected is not { Id: not DownloadQueue.MainId } q) return;
        _mgr.RemoveQueue(q.Id);
        var opt = Queues.First(o => o.Id == q.Id);
        _selected = null;
        _selectedOption = null;
        Queues.Remove(opt);
        SelectedQueue = Queues.FirstOrDefault();
    }

    /// <summary>Called when the dialog closes with OK / Apply.</summary>
    public void Save()
    {
        ApplyToQueue();
        try { _mgr.Save(); } catch (IOException) { }
    }
}
