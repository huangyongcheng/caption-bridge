using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using CaptionBridge.Core.Analysis;
using CaptionBridge.Core.Config;

namespace CaptionBridge.App;

/// <summary>State of the AI assistant panel. UI thread only.</summary>
public sealed class AssistantViewModel : Observable
{
    private MeetingInsight? _insight;
    private string _status = "";
    private string _hint = "Waiting for captions…";
    private bool _isBusy;
    private bool _canAnalyze;

    public string Status { get => _status; set => Set(ref _status, value); }
    /// <summary>Centred text while there is no analysis to show.</summary>
    public string Hint { get => _hint; set => Set(ref _hint, value); }
    public bool IsBusy { get => _isBusy; set { if (Set(ref _isBusy, value)) Raise(nameof(CanRefresh)); } }
    /// <summary>There are caption lines and an API key.</summary>
    public bool CanAnalyze { get => _canAnalyze; set { if (Set(ref _canAnalyze, value)) Raise(nameof(CanRefresh)); } }
    public bool CanRefresh => CanAnalyze && !IsBusy;

    public bool HasInsight => _insight != null;
    public bool ShowHint => _insight == null;
    public string Summary => _insight?.Summary ?? "";
    public IReadOnlyList<string> KeyPoints => _insight?.KeyPoints ?? [];
    public IReadOnlyList<string> Decisions => _insight?.Decisions ?? [];
    public IReadOnlyList<string> ActionItems => _insight?.ActionItems ?? [];
    public IReadOnlyList<SuggestedQuestion> Questions => _insight?.Questions ?? [];
    public bool HasKeyPoints => KeyPoints.Count > 0;
    public bool HasDecisions => Decisions.Count > 0;
    public bool HasActionItems => ActionItems.Count > 0;
    public bool HasQuestions => Questions.Count > 0;

    /// <summary>Shows an analysis; null clears the panel (a new meeting started).</summary>
    public void Show(MeetingInsight? insight)
    {
        _insight = insight;
        foreach (var n in new[]
                 {
                     nameof(HasInsight), nameof(ShowHint), nameof(Summary), nameof(KeyPoints), nameof(Decisions), nameof(ActionItems),
                     nameof(Questions), nameof(HasKeyPoints), nameof(HasDecisions), nameof(HasActionItems), nameof(HasQuestions),
                 })
            Raise(n);
    }
}

/// <summary>Always-on-top panel: live summary of the meeting and questions worth asking.</summary>
public partial class AssistantWindow : Window
{
    private readonly AssistantViewModel _vm;

    public event Action? RefreshRequested;
    public event Action? HideRequested;

    public AssistantWindow(AssistantViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        DataContext = vm;
        SourceInitialized += (_, _) =>
            NativeMethods.SetExStyle(new WindowInteropHelper(this).Handle, NativeMethods.WS_EX_TOOLWINDOW, true); // no Alt+Tab entry
    }

    /// <param name="beside">Without a saved position, the panel goes next to this window (the caption overlay).</param>
    public void ApplyPlacement(AnalysisOptions o, Window? beside = null)
    {
        Width = Math.Max(MinWidth, o.Width);
        Height = Math.Max(MinHeight, o.Height);
        var area = SystemParameters.WorkArea;
        var onScreen = !double.IsNaN(o.Left) && !double.IsNaN(o.Top) &&
                       o.Left >= SystemParameters.VirtualScreenLeft - 50 && o.Top >= SystemParameters.VirtualScreenTop - 50 &&
                       o.Left < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 50 &&
                       o.Top < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 50;
        if (onScreen)
        {
            Left = o.Left;
            Top = o.Top;
            return;
        }
        const double gap = 12;
        var screenLeft = SystemParameters.VirtualScreenLeft;
        var screenRight = screenLeft + SystemParameters.VirtualScreenWidth;
        if (beside != null && beside.Left + beside.Width + gap + Width <= screenRight)
        {
            Left = beside.Left + beside.Width + gap;
            Top = beside.Top;
        }
        else if (beside != null && beside.Left - gap - Width >= screenLeft)
        {
            Left = beside.Left - gap - Width;
            Top = beside.Top;
        }
        else
        {
            Left = area.Right - Width - 24;
            Top = area.Top + 24;
        }
    }

    public void SavePlacement(AnalysisOptions o)
    {
        o.Left = Left;
        o.Top = Top;
        o.Width = Width;
        o.Height = Height;
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => RefreshRequested?.Invoke();
    private void OnHide(object sender, RoutedEventArgs e) => HideRequested?.Invoke();

    private void OnQuestionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string question }) return;
        try
        {
            Clipboard.SetText(question);
            _vm.Status = "Copied: " + question;
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            _vm.Status = "The clipboard is busy, try again.";
        }
    }

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch (InvalidOperationException) { }
    }
}
