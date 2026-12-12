using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using CaptionBridge.Core.Captions;
using CaptionBridge.Core.Config;
using CaptionBridge.Core.Translation;

namespace CaptionBridge.App;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One button of the meeting-type picker.</summary>
public sealed record MeetingChoice(string Name, bool IsSelected);

/// <summary>One line in the overlay.</summary>
public sealed class CaptionLineViewModel(string lineId) : Observable
{
    private string _speaker = "";
    private string _primary = "";
    private string _secondary = "";
    private bool _isPending = true;
    private bool _isFallback;

    public string LineId { get; } = lineId;

    /// <summary>Last good translation, kept so a discarded revision can fall back to it.</summary>
    public CaptionTranslation? LastTranslation { get; set; }

    public string Speaker { get => _speaker; set { if (Set(ref _speaker, value)) Raise(nameof(SpeakerLabel)); } }
    public string SpeakerLabel => Speaker.Length > 0 ? Speaker + ": " : "";
    /// <summary>Large text: Vietnamese once translated, otherwise the English being spoken (italic).</summary>
    public string Primary { get => _primary; set => Set(ref _primary, value); }
    /// <summary>Small muted text: the original English.</summary>
    public string Secondary { get => _secondary; set { if (Set(ref _secondary, value)) Raise(nameof(HasSecondary)); } }
    public bool HasSecondary => Secondary.Length > 0;
    public bool IsPending { get => _isPending; set => Set(ref _isPending, value); }
    public bool IsFallback { get => _isFallback; set => Set(ref _isFallback, value); }
}

/// <summary>
/// Overlay state. All methods must be called on the UI thread (App marshals reader/queue events).
/// </summary>
public sealed class OverlayViewModel : Observable
{
    private readonly Dictionary<string, CaptionLineViewModel> _byId = new();
    private OverlayOptions _options;
    private string _status = "Starting…";
    private bool _isReading;
    private bool _clickThrough;

    public OverlayViewModel(OverlayOptions options) => _options = options;

    public const int HistoryLines = 100;
    public ObservableCollection<CaptionLineViewModel> Lines { get; } = new();

    public double FontSize => _options.FontSize;
    public double SecondaryFontSize => Math.Max(10, Math.Round(_options.FontSize * 0.6));
    public double SpeakerFontSize => Math.Max(10, Math.Round(_options.FontSize * 0.8));
    public bool ShowOriginal => _options.ShowOriginal;
    public Brush PanelBrush
    {
        get
        {
            var alpha = (byte)Math.Round(Math.Clamp(_options.Opacity, 0.05, 1) * 255);
            var b = new SolidColorBrush(Color.FromArgb(alpha, 0x12, 0x16, 0x1C));
            b.Freeze();
            return b;
        }
    }

    public string Status { get => _status; private set { if (Set(ref _status, value)) Raise(nameof(ShowHint)); } }
    public bool IsReading { get => _isReading; private set { if (Set(ref _isReading, value)) Raise(nameof(ShowHint)); } }
    /// <summary>Big centred status while there is nothing else to show.</summary>
    public bool ShowHint => Lines.Count == 0;
    public bool ClickThrough { get => _clickThrough; set => Set(ref _clickThrough, value); }

    private IReadOnlyList<string> _meetingTypes = Array.Empty<string>();
    private string _meetingType = "";
    private bool _askMeetingType;

    /// <summary>Meeting types (transcript sub-folders) offered in the overlay.</summary>
    public IReadOnlyList<string> MeetingTypes
    {
        get => _meetingTypes;
        set { if (Set(ref _meetingTypes, value)) Raise(nameof(MeetingChoices)); }
    }
    /// <summary>Type of the current meeting: where its transcript is saved.</summary>
    public string MeetingType
    {
        get => _meetingType;
        set { if (Set(ref _meetingType, value)) { Raise(nameof(MeetingLabel)); Raise(nameof(MeetingChoices)); } }
    }
    public string MeetingLabel => $"📁 {MeetingType}  ▾";
    /// <summary>Buttons of the picker bar, with the current type marked.</summary>
    public IReadOnlyList<MeetingChoice> MeetingChoices =>
        MeetingTypes.Select(t => new MeetingChoice(t, string.Equals(t, MeetingType, StringComparison.OrdinalIgnoreCase))).ToList();
    /// <summary>Show the meeting-type picker bar (a new meeting started, or the user wants to change it).</summary>
    public bool AskMeetingType { get => _askMeetingType; set => Set(ref _askMeetingType, value); }

    public void ApplyOptions(OverlayOptions options)
    {
        _options = options;
        foreach (var n in new[] { nameof(FontSize), nameof(SecondaryFontSize), nameof(SpeakerFontSize), nameof(ShowOriginal), nameof(PanelBrush) })
            Raise(n);
        foreach (var line in Lines.ToList())
            if (line.LastTranslation is { } t) ShowTranslation(line, t);
        Trim();
    }

    public void SetStatus(ReaderStatus status)
    {
        Status = status.Message;
        IsReading = status.State == ReaderState.Reading;
    }

    public void OnPartial(CaptionEvent e)
    {
        var line = GetOrAdd(e.LineId);
        line.Speaker = e.Speaker;
        line.Primary = e.Text;
        line.Secondary = "";
        line.IsPending = true;
    }

    public void OnFinal(CaptionEvent e)
    {
        var line = GetOrAdd(e.LineId);
        line.Speaker = e.Speaker;
        line.Primary = e.Text;
        line.Secondary = "";
        line.IsPending = true; // stays italic until the translation arrives
    }

    public void OnDiscarded(CaptionEvent e)
    {
        if (!_byId.TryGetValue(e.LineId, out var line)) return;
        if (line.LastTranslation is { } t) ShowTranslation(line, t);
        else Remove(line);
    }

    public void OnTranslated(CaptionTranslation t)
    {
        if (!_byId.TryGetValue(t.LineId, out var line)) return; // already scrolled out of the overlay
        line.LastTranslation = t;
        ShowTranslation(line, t);
    }

    private void ShowTranslation(CaptionLineViewModel line, CaptionTranslation t)
    {
        line.Speaker = t.Speaker;
        line.Primary = t.Translated;
        line.Secondary = t.IsFallback ? "(not translated)" : _options.ShowOriginal ? t.Original : "";
        line.IsFallback = t.IsFallback;
        line.IsPending = false;
    }

    public void Clear()
    {
        Lines.Clear();
        _byId.Clear();
        Raise(nameof(ShowHint));
    }

    private CaptionLineViewModel GetOrAdd(string lineId)
    {
        if (_byId.TryGetValue(lineId, out var existing)) return existing;
        var line = new CaptionLineViewModel(lineId);
        _byId[lineId] = line;
        Lines.Add(line);
        Trim();
        Raise(nameof(ShowHint));
        return line;
    }

    private void Remove(CaptionLineViewModel line)
    {
        Lines.Remove(line);
        _byId.Remove(line.LineId);
        Raise(nameof(ShowHint));
    }

    private void Trim()
    {
        // The overlay shows as many of these as fit its height; older ones are reachable with the mouse wheel.
        while (Lines.Count > HistoryLines)
        {
            _byId.Remove(Lines[0].LineId);
            Lines.RemoveAt(0);
        }
    }
}
