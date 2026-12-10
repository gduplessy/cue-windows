// Ported from macos/Sources/CueCore/Agents/Orchestrator/CallOrchestrator.swift @ upstream 3c93cab
// Windows: the @Observable stored and computed properties, split out because INotifyPropertyChanged
// needs a backing field per property. Lists are replaced, never mutated in place.
using Cue.Core.Audio;
using Cue.Core.Calendar;
using Cue.Core.Models;

namespace Cue.Core.Agents.Orchestrator;

public sealed partial class CallOrchestrator
{
    private CallSessionState _state = CallSessionState.Idle;
    private string _activeCallName = "Live Call";
    private SessionOrigin _sessionOrigin = new SessionOrigin.Manual();
    private CalendarMeetingContext? _activeCalendarMeeting;
    private PendingAutoEnd? _pendingAutoEnd;
    private CallEndReason? _lastCallEndReason;
    private string? _lastEndedTrackedFamilyKey;
    private DateTimeOffset? _startedAt;
    private string? _errorMessage;
    private bool _remoteSilentWarning;
    private float _micLevel;
    private float _remoteLevel;
    private IReadOnlyList<TranscriptSegment> _transcript = [];
    private string _volatileLocalText = "";
    private string _volatileRemoteText = "";
    private CallDossier? _dossier;
    private IReadOnlyList<TipCard> _tips = [];
    private IReadOnlyList<CardLink> _referencedLinks = [];
    private IReadOnlyList<PreemptedQuestion> _preemptedQuestions = [];
    private IReadOnlyList<ResearchWorkerStatus> _workers = [];
    private bool _isBriefingLoading;
    private bool _isCoachingTurnActive;
    private bool _isExtractingIntents;
    private bool _isPreempting;
    private string? _lastExtractorSummary;
    private PostCallReport? _lastReport;
    private bool _isSyncingPostCall;
    private bool _isUpdatingMemory;
    private bool _isCompactingMemory;
    private string? _lastMemoryStatusMessage;
    private string? _resumableMarkdownPath;
    private DateTimeOffset? _resumableEndedAt;

    public CallSessionState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(CanResumeLastSession));
                OnPropertyChanged(nameof(HasClearableUIContent));
                OnSessionStateChanged?.Invoke(value);
            }
        }
    }

    public Action<CallSessionState>? OnSessionStateChanged { get; set; }

    public Action<PendingAutoEnd?>? OnPendingAutoEndChanged { get; set; }

    public Action<string?>? OnTrackedFamilyChanged { get; set; }

    public string ActiveCallName
    {
        get => _activeCallName;
        set => SetProperty(ref _activeCallName, value);
    }

    public SessionOrigin SessionOrigin
    {
        get => _sessionOrigin;
        private set => SetProperty(ref _sessionOrigin, value);
    }

    public CalendarMeetingContext? ActiveCalendarMeeting
    {
        get => _activeCalendarMeeting;
        internal set => SetProperty(ref _activeCalendarMeeting, value);
    }

    public PendingAutoEnd? PendingAutoEnd
    {
        get => _pendingAutoEnd;
        internal set => SetProperty(ref _pendingAutoEnd, value);
    }

    public CallEndReason? LastCallEndReason
    {
        get => _lastCallEndReason;
        private set => SetProperty(ref _lastCallEndReason, value);
    }

    public string? LastEndedTrackedFamilyKey
    {
        get => _lastEndedTrackedFamilyKey;
        private set => SetProperty(ref _lastEndedTrackedFamilyKey, value);
    }

    public DateTimeOffset? StartedAt
    {
        get => _startedAt;
        set => SetProperty(ref _startedAt, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public bool RemoteSilentWarning
    {
        get => _remoteSilentWarning;
        set => SetProperty(ref _remoteSilentWarning, value);
    }

    /// <summary>Live microphone meter, 0...1.</summary>
    public float MicLevel
    {
        get => _micLevel;
        set => SetProperty(ref _micLevel, value);
    }

    /// <summary>Live system-audio meter, 0...1.</summary>
    public float RemoteLevel
    {
        get => _remoteLevel;
        set => SetProperty(ref _remoteLevel, value);
    }

    /// <summary>Live transcript preview, bounded to <see cref="MaxLiveTranscriptSegments"/>; the full call stays in the context store.</summary>
    public IReadOnlyList<TranscriptSegment> Transcript
    {
        get => _transcript;
        set
        {
            if (SetProperty(ref _transcript, value))
            {
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public string VolatileLocalText
    {
        get => _volatileLocalText;
        set => SetProperty(ref _volatileLocalText, value);
    }

    public string VolatileRemoteText
    {
        get => _volatileRemoteText;
        set => SetProperty(ref _volatileRemoteText, value);
    }

    public CallDossier? Dossier
    {
        get => _dossier;
        set
        {
            if (SetProperty(ref _dossier, value))
            {
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public IReadOnlyList<TipCard> Tips
    {
        get => _tips;
        set
        {
            if (SetProperty(ref _tips, value))
            {
                OnPropertyChanged(nameof(VisibleTips));
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public IReadOnlyList<CardLink> ReferencedLinks
    {
        get => _referencedLinks;
        set
        {
            if (SetProperty(ref _referencedLinks, value))
            {
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public IReadOnlyList<PreemptedQuestion> PreemptedQuestions
    {
        get => _preemptedQuestions;
        set
        {
            if (SetProperty(ref _preemptedQuestions, value))
            {
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public IReadOnlyList<ResearchWorkerStatus> Workers
    {
        get => _workers;
        set
        {
            if (SetProperty(ref _workers, value))
            {
                OnPropertyChanged(nameof(RunningWorkerCount));
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public bool IsBriefingLoading
    {
        get => _isBriefingLoading;
        set => SetProperty(ref _isBriefingLoading, value);
    }

    public bool IsCoachingTurnActive
    {
        get => _isCoachingTurnActive;
        set => SetProperty(ref _isCoachingTurnActive, value);
    }

    public bool IsExtractingIntents
    {
        get => _isExtractingIntents;
        set => SetProperty(ref _isExtractingIntents, value);
    }

    public bool IsPreempting
    {
        get => _isPreempting;
        set => SetProperty(ref _isPreempting, value);
    }

    public string? LastExtractorSummary
    {
        get => _lastExtractorSummary;
        set => SetProperty(ref _lastExtractorSummary, value);
    }

    public PostCallReport? LastReport
    {
        get => _lastReport;
        set
        {
            if (SetProperty(ref _lastReport, value))
            {
                OnPropertyChanged(nameof(CanResumeLastSession));
                OnPropertyChanged(nameof(HasClearableUIContent));
            }
        }
    }

    public bool IsSyncingPostCall
    {
        get => _isSyncingPostCall;
        set
        {
            if (SetProperty(ref _isSyncingPostCall, value))
            {
                OnPropertyChanged(nameof(CanResumeLastSession));
            }
        }
    }

    public bool IsUpdatingMemory
    {
        get => _isUpdatingMemory;
        set => SetProperty(ref _isUpdatingMemory, value);
    }

    public bool IsCompactingMemory
    {
        get => _isCompactingMemory;
        set => SetProperty(ref _isCompactingMemory, value);
    }

    public string? LastMemoryStatusMessage
    {
        get => _lastMemoryStatusMessage;
        set => SetProperty(ref _lastMemoryStatusMessage, value);
    }

    internal string? ResumableMarkdownPath
    {
        get => _resumableMarkdownPath;
        set
        {
            if (SetProperty(ref _resumableMarkdownPath, value))
            {
                OnPropertyChanged(nameof(CanResumeLastSession));
            }
        }
    }

    internal DateTimeOffset? ResumableEndedAt
    {
        get => _resumableEndedAt;
        set
        {
            if (SetProperty(ref _resumableEndedAt, value))
            {
                OnPropertyChanged(nameof(CanResumeLastSession));
            }
        }
    }

    /// <summary>Canonical tracked conferencing app family key for the current session (auto-detected or late-bound).</summary>
    public string? TrackedFamilyKey => _callEndMonitor.TrackedFamilyKey ?? SessionOrigin.FamilyKey;

    /// <summary>Whether the most recently ended session can be resumed (within 15 minutes and not yet synced).</summary>
    public bool CanResumeLastSession
    {
        get
        {
            if (State != CallSessionState.Idle
                || LastReport is not { } report
                || string.IsNullOrEmpty(ResumableMarkdownPath)
                || ResumableEndedAt is not { } endedAt
                || IsSyncingPostCall
                || report.SyncedWithAgent)
            {
                return false;
            }
            return (_nowProvider() - endedAt).TotalSeconds <= ResumeTTLSeconds;
        }
    }

    /// <summary>Non-dismissed cards: pinned first, then newest update, then priority.</summary>
    public IReadOnlyList<TipCard> VisibleTips =>
        [.. Tips.Where(t => !t.IsDismissed)
            .OrderByDescending(t => t.IsPinned)
            .ThenByDescending(t => t.UpdatedAt)
            .ThenByDescending(t => t.Priority)];

    public int RunningWorkerCount => Workers.Count(w => w.State == WorkerState.Running);

    /// <summary>Whether the HUD currently has cards, recaps, briefs, or transcript lines that can be cleared.</summary>
    public bool HasClearableUIContent =>
        Tips.Count > 0
        || PreemptedQuestions.Count > 0
        || ReferencedLinks.Count > 0
        || Dossier is not null
        || ErrorMessage is not null
        || (State == CallSessionState.Idle && (LastReport is not null || Transcript.Count > 0 || Workers.Count > 0));
}
