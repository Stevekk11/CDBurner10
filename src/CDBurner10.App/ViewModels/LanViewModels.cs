using System.Collections.ObjectModel;
using CDBurner10.App.Converters;
using CDBurner10.App.Services;
using CDBurner10.Core.Lan;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;

namespace CDBurner10.App.ViewModels;

public sealed partial class LanPeerItemViewModel : ObservableObject
{
    public string PeerId { get; }
    public bool IsManual { get; }
    public bool IsLocal { get; }

    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _endpoint = string.Empty;
    [ObservableProperty] private string _appVersion = string.Empty;
    [ObservableProperty] private string _certFingerprint = string.Empty;
    [ObservableProperty] private string _shortFingerprint = "—";
    [ObservableProperty] private LanPeerTrustState _trustState;
    [ObservableProperty] private string _trustBadgeText = Loc.T("Discovered");
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _busyText = string.Empty;
    [ObservableProperty] private string _drivesSummaryText = Loc.T("Click 'Query Drives' to inspect optical drives");
    [ObservableProperty] private string _lastError = string.Empty;
    [ObservableProperty] private bool _isSelected = true;
    [ObservableProperty] private LanDriveSummary? _selectedDrive;

    public ObservableCollection<LanDriveSummary> Drives { get; } = [];

    public LanPeerInfo Model { get; private set; }

    public Visibility HasErrorVisibility => string.IsNullOrWhiteSpace(LastError) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility BusyVisibility => IsBusy ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RemoveVisibility => IsManual ? Visibility.Visible : Visibility.Collapsed;
    public Visibility TrustButtonVisibility => !IsLocal && !string.IsNullOrWhiteSpace(CertFingerprint) && TrustState != LanPeerTrustState.Trusted
        ? Visibility.Visible
        : Visibility.Collapsed;
    public Visibility DriveSelectorVisibility => Drives.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string TrustButtonLabel => TrustState == LanPeerTrustState.FingerprintMismatch ? Loc.T("Re-Trust Key") : Loc.T("Trust Peer");
    public string PeerIconGlyph => IsLocal ? "\uE770" : "\uE977";

    public LanPeerItemViewModel(LanPeerInfo model, bool initiallySelected = true)
    {
        PeerId = model.PeerId;
        IsManual = model.IsManual;
        IsLocal = model.IsLocal;
        Model = model;
        _isSelected = initiallySelected;
        UpdateFromModel(model);
    }

    public void UpdateFromModel(LanPeerInfo model)
    {
        Model = model;
        DisplayName = model.DisplayName;
        Endpoint = model.IsLocal ? Loc.T("Local PC") : model.Endpoint;
        AppVersion = string.IsNullOrWhiteSpace(model.AppVersion) || model.AppVersion == "unknown"
            ? ""
            : $"v{model.AppVersion}";
        CertFingerprint = model.CertFingerprint;
        ShortFingerprint = model.ShortFingerprint;
        TrustState = model.TrustState;
        TrustBadgeText = model.IsLocal
            ? Loc.T("Local PC")
            : model.TrustState switch
            {
                LanPeerTrustState.Trusted => Loc.T("Trusted (TLS Verified)"),
                LanPeerTrustState.FingerprintMismatch => Loc.T("Key Mismatch!"),
                LanPeerTrustState.AuthFailed => Loc.T("Auth Failed"),
                _ => model.IsManual ? Loc.T("Manual Peer") : Loc.T("Discovered")
            };
        IsBusy = model.IsBusy;
        BusyText = string.IsNullOrWhiteSpace(model.ActiveOperationSummary)
            ? Loc.T("Busy")
            : Loc.F("Busy: {0}", model.ActiveOperationSummary);
        LastError = model.LastError ?? string.Empty;

        if (model.Drives is { Count: > 0 })
        {
            string? prevLetter = SelectedDrive?.Letter;
            Drives.Clear();
            foreach (var d in model.Drives)
                Drives.Add(d);

            SelectedDrive = Drives.FirstOrDefault(d => d.Letter.Equals(prevLetter, StringComparison.OrdinalIgnoreCase))
                            ?? Drives.FirstOrDefault(d => d.IsWriter)
                            ?? Drives.FirstOrDefault();

            DrivesSummaryText = Drives.Count == 1
                ? Drives[0].ToString()
                : Loc.F("{0} optical drives detected", Drives.Count);
        }
        else if (model.Drives is not null && model.TrustState == LanPeerTrustState.Trusted)
        {
            Drives.Clear();
            SelectedDrive = null;
            DrivesSummaryText = Loc.T("No optical drive detected on peer");
        }
        else
        {
            DrivesSummaryText = model.IsLocal
                ? Loc.T("Local optical drives ready")
                : Loc.T("Click 'Query Drives' to authenticate and inspect optical drives");
        }

        OnPropertyChanged(nameof(HasErrorVisibility));
        OnPropertyChanged(nameof(BusyVisibility));
        OnPropertyChanged(nameof(TrustButtonVisibility));
        OnPropertyChanged(nameof(TrustButtonLabel));
        OnPropertyChanged(nameof(DriveSelectorVisibility));
    }
}

public sealed partial class LanPeerProgressViewModel : ObservableObject
{
    public string BatchId { get; }
    public string OperationId { get; }
    public string PeerId { get; }
    public bool IsLocal { get; }
    public DateTime StartedAtUtc { get; }

    [ObservableProperty] private string _peerDisplayName = string.Empty;
    [ObservableProperty] private string _endpoint = string.Empty;
    [ObservableProperty] private string _driveDisplayName = string.Empty;
    [ObservableProperty] private LanPeerOpState _state = LanPeerOpState.Pending;
    [ObservableProperty] private string _phaseBadgeText = Loc.T("Queued");
    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _percentText = "0%";
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private bool _showError;
    [ObservableProperty] private bool _showPaused;
    [ObservableProperty] private string _statusMessage = Loc.T("Queued...");
    [ObservableProperty] private string _detailText = string.Empty;
    [ObservableProperty] private string _errorMessage = string.Empty;
    [ObservableProperty] private DateTime? _finishedAtUtc;

    private int _lastBufferPercent;
    private TimeSpan _lastTimeRemaining;
    private LanOperationProgressEvent? _lastEvent;

    public string PeerIconGlyph => IsLocal ? "\uE770" : "\uE977";
    public bool IsTerminal => State is LanPeerOpState.Completed or LanPeerOpState.Cancelled or LanPeerOpState.Failed;
    public bool CanCancel => !IsTerminal;
    public Visibility CancelVisibility => CanCancel ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ErrorVisibility => string.IsNullOrWhiteSpace(ErrorMessage) ? Visibility.Collapsed : Visibility.Visible;

    public LanPeerProgressViewModel(string batchId, LanPeerOperationHandle handle, DateTime batchStartedUtc)
    {
        BatchId = batchId;
        OperationId = handle.OperationId;
        PeerId = handle.Peer.PeerId;
        IsLocal = handle.Peer.IsLocal;
        StartedAtUtc = batchStartedUtc;
        _peerDisplayName = handle.Peer.DisplayName;
        _endpoint = handle.Peer.IsLocal ? Loc.T("Local PC") : handle.Peer.Endpoint;
        UpdateFromEvent(handle.Latest);
    }

    public void RefreshLocalization()
    {
        if (_lastEvent is not null)
            UpdateFromEvent(_lastEvent);
    }

    public void UpdateFromEvent(LanOperationProgressEvent ev)
    {
        _lastEvent = ev;
        PeerDisplayName = ev.PeerDisplayName;
        Endpoint = IsLocal ? Loc.T("Local PC") : ev.Endpoint;
        DriveDisplayName = string.IsNullOrWhiteSpace(ev.DriveDisplayName) ? Loc.T("Optical Drive") : ev.DriveDisplayName;
        State = ev.State;
        PhaseBadgeText = FormatPhaseLabel(ev.State);

        double clamped = Math.Clamp(ev.Percent, 0, 100);
        Percent = ev.State == LanPeerOpState.Completed ? 100 : clamped;
        PercentText = ev.State switch
        {
            LanPeerOpState.Completed => "100%",
            LanPeerOpState.Failed => Loc.T("Failed"),
            LanPeerOpState.Cancelled => Loc.T("Cancelled"),
            _ => $"{(int)Math.Round(Percent)}%"
        };

        IsIndeterminate = ev.State is LanPeerOpState.Pending or LanPeerOpState.Connecting or LanPeerOpState.Authenticating
                          || (ev.State == LanPeerOpState.Preparing && clamped <= 0);
        ShowError = ev.State == LanPeerOpState.Failed;
        ShowPaused = ev.State == LanPeerOpState.Cancelled;
        StatusMessage = string.IsNullOrWhiteSpace(ev.Message) ? PhaseBadgeText : Loc.T(ev.Message);
        ErrorMessage = ev.ErrorMessage ?? string.Empty;

        _lastBufferPercent = ev.BufferPercent;
        _lastTimeRemaining = ev.TimeRemaining;

        if (IsTerminal && !FinishedAtUtc.HasValue)
            FinishedAtUtc = DateTime.UtcNow;

        RefreshElapsedText();

        OnPropertyChanged(nameof(IsTerminal));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(CancelVisibility));
        OnPropertyChanged(nameof(ErrorVisibility));
    }

    public void RefreshElapsedText()
    {
        var end = FinishedAtUtc ?? DateTime.UtcNow;
        var elapsed = end - StartedAtUtc;
        if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;

        var parts = new List<string>(3)
        {
            $"{Loc.T("Elapsed")}: {FormatHelper.FormatDuration(elapsed)}"
        };

        if (!IsTerminal && _lastTimeRemaining > TimeSpan.Zero)
            parts.Add($"{Loc.T("Remaining")}: ~{FormatHelper.FormatDuration(_lastTimeRemaining)}");

        if (!IsTerminal && (State is LanPeerOpState.Burning or LanPeerOpState.ClosingSession or LanPeerOpState.Grabbing
            || (State == LanPeerOpState.Converting && _lastBufferPercent > 0)))
        {
            string label = State is LanPeerOpState.Grabbing or LanPeerOpState.Converting
                ? Loc.T("Drive Read Buffer")
                : Loc.T("Buffer");
            parts.Add($"{label}: {_lastBufferPercent}%");
        }

        DetailText = string.Join("  •  ", parts);
    }

    private static string FormatPhaseLabel(LanPeerOpState state) => state switch
    {
        LanPeerOpState.Pending => Loc.T("Queued"),
        LanPeerOpState.Connecting => Loc.T("Connecting"),
        LanPeerOpState.Authenticating => Loc.T("Authenticating"),
        LanPeerOpState.Transferring => Loc.T("Transferring ISO"),
        LanPeerOpState.Preparing => Loc.T("Preparing"),
        LanPeerOpState.Grabbing => Loc.T("Reading Disc"),
        LanPeerOpState.Converting => Loc.T("Converting to MP4"),
        LanPeerOpState.Burning => Loc.T("Burning"),
        LanPeerOpState.ClosingSession => Loc.T("Closing Session"),
        LanPeerOpState.Verifying => Loc.T("Verifying"),
        LanPeerOpState.Erasing => Loc.T("Erasing"),
        LanPeerOpState.Completed => Loc.T("Completed"),
        LanPeerOpState.Cancelled => Loc.T("Cancelled"),
        LanPeerOpState.Failed => Loc.T("Failed"),
        _ => state.ToString()
    };
}
