using System.Collections.ObjectModel;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.App.ViewModels;
using CDBurner10.Core.Lan;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;
using WinRT.Interop;

namespace CDBurner10.App.Views;

public sealed partial class LanOperationsWindow : Window
{
    public ObservableCollection<LanPeerProgressViewModel> PeerItems { get; } = [];

    private readonly List<LanBatchExecution> _trackedBatches = [];
    private readonly DispatcherQueueTimer _elapsedTimer;
    private LanBatchExecution? _activeBatch;
    private bool _suppressBatchSelector;

    public LanOperationsWindow(LanBatchExecution? initialBatch = null)
    {
        InitializeComponent();
        ConfigureWindow();

        if (Content is FrameworkElement root && App.MainWindow?.Content is FrameworkElement mainRoot)
            root.RequestedTheme = mainRoot.RequestedTheme;

        Title = Loc.T("CDBurner10 — LAN Operations Progress");
        LocalizationService.Current.TranslateTree(Content as DependencyObject);
        LocalizationService.Current.LanguageChanged += OnLanguageChanged;

        _elapsedTimer = DispatcherQueue.CreateTimer();
        _elapsedTimer.Interval = TimeSpan.FromSeconds(1);
        _elapsedTimer.Tick += (_, _) => OnElapsedTimerTick();

        AppServices.Current.Lan.BatchStarted += OnLanBatchStarted;
        Closed += LanOperationsWindow_Closed;

        // Populate any existing recent batches from coordinator
        foreach (var existing in AppServices.Current.Lan.Batches)
        {
            _trackedBatches.Add(existing);
        }

        if (initialBatch is not null)
        {
            AttachBatch(initialBatch);
        }
        else if (_trackedBatches.Count > 0)
        {
            SelectBatch(_trackedBatches[0]);
            RefreshBatchSelector();
        }
        else
        {
            UpdateSummaryUi();
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            Title = Loc.T("CDBurner10 — LAN Operations Progress");
            LocalizationService.Current.TranslateTree(Content as DependencyObject);
            foreach (var item in PeerItems)
                item.RefreshLocalization();
            UpdateSummaryUi();
        });
    }

    private void ConfigureWindow()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        var appWindow = AppWindow.GetFromWindowId(windowId);
        WindowSizingHelper.ResizeForDpi(appWindow, hwnd, windowId, 780, 580);
    }

    public void AttachBatch(LanBatchExecution batch)
    {
        ArgumentNullException.ThrowIfNull(batch);

        if (!_trackedBatches.Any(b => b.BatchId == batch.BatchId))
        {
            _trackedBatches.Insert(0, batch);
        }

        SelectBatch(batch);
        RefreshBatchSelector();
    }

    private void OnLanBatchStarted(object? sender, LanBatchExecution batch)
    {
        DispatcherQueue.TryEnqueue(() => AttachBatch(batch));
    }

    private void SelectBatch(LanBatchExecution? batch)
    {
        if (_activeBatch is not null)
        {
            _activeBatch.PeerProgressChanged -= OnActiveBatchPeerProgressChanged;
            _activeBatch.BatchCompleted -= OnActiveBatchCompleted;
        }

        _activeBatch = batch;
        PeerItems.Clear();

        if (batch is not null)
        {
            foreach (var handle in batch.PeerHandles)
            {
                PeerItems.Add(new LanPeerProgressViewModel(batch.BatchId, handle, batch.StartedAtUtc));
            }

            batch.PeerProgressChanged += OnActiveBatchPeerProgressChanged;
            batch.BatchCompleted += OnActiveBatchCompleted;

            if (!batch.IsCompleted)
                _elapsedTimer.Start();
            else
                _elapsedTimer.Stop();
        }
        else
        {
            _elapsedTimer.Stop();
        }

        UpdateSummaryUi();
    }

    private void OnActiveBatchPeerProgressChanged(object? sender, LanOperationProgressEvent ev)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_activeBatch is null || !ReferenceEquals(sender, _activeBatch))
                return;

            var item = PeerItems.FirstOrDefault(p =>
                p.OperationId.Equals(ev.OperationId, StringComparison.OrdinalIgnoreCase));
            item?.UpdateFromEvent(ev);
            UpdateSummaryUi();
        });
    }

    private void OnActiveBatchCompleted(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _activeBatch))
                return;

            _elapsedTimer.Stop();
            foreach (var item in PeerItems)
                item.RefreshElapsedText();
            UpdateSummaryUi();
        });
    }

    private void OnElapsedTimerTick()
    {
        if (_activeBatch is null)
        {
            _elapsedTimer.Stop();
            return;
        }

        foreach (var item in PeerItems)
        {
            if (!item.IsTerminal)
                item.RefreshElapsedText();
        }

        UpdateSummaryUi();
    }

    private void UpdateSummaryUi()
    {
        if (_activeBatch is null || PeerItems.Count == 0)
        {
            EmptyStatePanel.Visibility = Visibility.Visible;
            PeerProgressList.Visibility = Visibility.Collapsed;
            BatchTitleText.Text = Loc.T("No Active LAN Batch");
            BatchCountsText.Text = Loc.T("Start an operation from the LAN Control page to monitor all peers here.");
            TitleBarSummaryText.Text = Loc.T("Multi-Machine Monitor");
            OverallProgressBar.Value = 0;
            OverallProgressBar.ShowError = false;
            OverallProgressBar.IsIndeterminate = false;
            OverallPercentText.Text = "0%";
            CancelAllButton.IsEnabled = false;
            ClearFinishedButton.IsEnabled = false;
            return;
        }

        EmptyStatePanel.Visibility = Visibility.Collapsed;
        PeerProgressList.Visibility = Visibility.Visible;

        int total = _activeBatch.PeerHandles.Count;
        int active = _activeBatch.ActiveCount;
        int completed = _activeBatch.CompletedCount;
        int failed = _activeBatch.FailedCount;
        int cancelled = _activeBatch.CancelledCount;
        int overallPct = _activeBatch.OverallPercent;

        var elapsedEnd = _activeBatch.FinishedAtUtc ?? DateTime.UtcNow;
        var elapsed = elapsedEnd - _activeBatch.StartedAtUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        BatchTitleText.Text = _activeBatch.Title;
        TitleBarSummaryText.Text = active > 0
            ? Loc.F("{0} of {1} running ({2}%)", active, total, overallPct)
            : Loc.F("Finished ({0} ok, {1} failed)", completed, failed);

        var statusParts = new List<string>
        {
            Loc.F("{0} peer(s)", total),
            Loc.F("{0} active", active),
            Loc.F("{0} completed", completed)
        };
        if (failed > 0) statusParts.Add(Loc.F("{0} failed", failed));
        if (cancelled > 0) statusParts.Add(Loc.F("{0} cancelled", cancelled));
        statusParts.Add($"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(elapsed)}");
        BatchCountsText.Text = string.Join("  •  ", statusParts);

        OverallProgressBar.IsIndeterminate = false;
        OverallProgressBar.Value = overallPct;
        OverallProgressBar.ShowError = failed > 0 && active == 0;
        OverallPercentText.Text = $"{overallPct}%";

        CancelAllButton.IsEnabled = active > 0;
        ClearFinishedButton.IsEnabled = _trackedBatches.Any(b => b.IsCompleted);
    }

    private void RefreshBatchSelector()
    {
        _suppressBatchSelector = true;
        BatchSelectorComboBox.Items.Clear();

        if (_trackedBatches.Count <= 1)
        {
            BatchSelectorComboBox.Visibility = Visibility.Collapsed;
            _suppressBatchSelector = false;
            return;
        }

        BatchSelectorComboBox.Visibility = Visibility.Visible;
        int selectedIdx = 0;
        for (int i = 0; i < _trackedBatches.Count; i++)
        {
            var b = _trackedBatches[i];
            BatchSelectorComboBox.Items.Add(new ComboBoxItem
            {
                Content = $"{b.Title} ({b.StartedAtUtc.ToLocalTime():HH:mm:ss})",
                Tag = b.BatchId
            });
            if (_activeBatch is not null && b.BatchId == _activeBatch.BatchId)
                selectedIdx = i;
        }

        BatchSelectorComboBox.SelectedIndex = selectedIdx;
        _suppressBatchSelector = false;
    }

    private void BatchSelectorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressBatchSelector) return;
        if (BatchSelectorComboBox.SelectedItem is ComboBoxItem item && item.Tag is string batchId)
        {
            var match = _trackedBatches.FirstOrDefault(b => b.BatchId == batchId);
            if (match is not null)
                SelectBatch(match);
        }
    }

    private void CancelPeerButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeBatch is null) return;
        if (sender is Button btn && btn.Tag is string peerId)
        {
            btn.IsEnabled = false;
            _activeBatch.CancelPeer(peerId);
        }
    }

    private void CancelAllButton_Click(object sender, RoutedEventArgs e)
    {
        if (_activeBatch is null) return;
        CancelAllButton.IsEnabled = false;
        _activeBatch.CancelAll();
    }

    private void ClearFinishedButton_Click(object sender, RoutedEventArgs e)
    {
        _trackedBatches.RemoveAll(b => b.IsCompleted);
        if (_activeBatch is not null && _activeBatch.IsCompleted)
        {
            SelectBatch(_trackedBatches.FirstOrDefault());
        }
        RefreshBatchSelector();
        UpdateSummaryUi();
    }

    private void LanOperationsWindow_Closed(object sender, WindowEventArgs args)
    {
        _elapsedTimer.Stop();
        LocalizationService.Current.LanguageChanged -= OnLanguageChanged;
        AppServices.Current.Lan.BatchStarted -= OnLanBatchStarted;
        if (_activeBatch is not null)
        {
            _activeBatch.PeerProgressChanged -= OnActiveBatchPeerProgressChanged;
            _activeBatch.BatchCompleted -= OnActiveBatchCompleted;
            _activeBatch = null;
        }
    }
}
