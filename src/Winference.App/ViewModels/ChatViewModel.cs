using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using Microsoft.UI.Dispatching;
using Winference.Core.Chat;
using Winference.Core.Models;
using Winference.Core.Rag;
using Winference.Core.Runtime;
using Winference.Core.Setup;

namespace Winference.App.ViewModels;

/// <summary>In-memory chat state backed by one qualified, app-owned runtime profile.</summary>
public sealed partial class ChatViewModel : INotifyPropertyChanged
{
    private readonly ShellViewModel _shell;
    private readonly RuntimeBroker _broker;
    private readonly ModelProfile _profile;
    private readonly ModelProfile _conversationProfile;
    private readonly DispatcherQueue _dispatcher;
    private readonly Func<CancellationToken, Task>? _activateRuntime;
    private readonly bool _allowLoad;
    private readonly ConversationSession? _history;
    private readonly string _modelId;
    private readonly ChatFeatures? _features;
    private LocalVectorIndex _documents = new();
    private string? _embeddedWith;
    private string _documentNotice = string.Empty;
    private bool _attaching;
    private const int MaxToolRounds = 3;
    private Guid _conversationId;
    private ConversationListItem? _selectedConversation;
    private bool _restoringConversation;
    private string _loadingDetail = "Preparing your saved model. You can write while it loads.";
    private RuntimeSnapshot _snapshot;
    private RuntimeAvailability? _availability;
    private CancellationTokenSource? _connectCancellation;
    private CancellationTokenSource? _generationCancellation;
    private Task? _connectTask;
    private Task? _generationTask;
    private bool _connecting;
    private bool _generating;
    private bool _modeTransitioning;
    private bool _shuttingDown;
    private bool _shutdownFailed;
    private bool _cleanupUnconfirmed;
    private bool _disposed;
    private Task? _shutdownTask;
    private string? _operationError;
    private long _selectionRevision;
    private Guid? _activeAttemptId;
    private string _contextNotice = string.Empty;
    private string? _switchDetail;
    private string _conversationQuery = string.Empty;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private string? _externalActivity;

    public ChatViewModel(ShellViewModel shell, RuntimeBroker broker, ModelProfile profile, DispatcherQueue dispatcher,
        ConversationSession? history = null, string? modelId = null, Func<CancellationToken, Task>? activateRuntime = null, bool allowLoad = true,
        ConversationCompatibility? conversationCompatibility = null, ChatFeatures? features = null)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
        _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        _profile = profile ?? throw new ArgumentNullException(nameof(profile));
        _profile.Validate();
        _conversationProfile = profile with { ConversationCompatibility = conversationCompatibility ?? profile.ConversationCompatibility };
        _conversationProfile.Validate();
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _snapshot = broker.Snapshot;
        _history = history;
        _modelId = modelId ?? profile.ModelFamilyId;
        _activateRuntime = activateRuntime;
        _allowLoad = allowLoad;
        _features = features;
        if (features?.Media is { } media) media.Changed += Media_Changed;

        ConnectCommand = new AsyncCommand(ConnectAsync, () => CanConnect, HandleCommandFailure);
        DisconnectCommand = new AsyncCommand(DisconnectAsync, () => CanDisconnect, HandleCommandFailure);
        SendCommand = new AsyncCommand(SendAsync, () => CanSend, HandleCommandFailure);
        StopCommand = new AsyncCommand(StopReplyAsync, () => CanStopReply, HandleCommandFailure);
        NewChatCommand = new AsyncCommand(NewChatAsync, () => CanNewChat, HandleCommandFailure);
        RetryCommand = new AsyncCommand(RetryAsync, () => CanRetryReply, HandleCommandFailure);
        Messages.CollectionChanged += Messages_CollectionChanged;

        _broker.Changed += Broker_Changed;
        _shell.PropertyChanged += Shell_PropertyChanged;
        if (_history is not null)
        {
            _history.PropertyChanged += History_PropertyChanged;
            RestoreConversation(_history.Open(_modelId, _conversationProfile));
            SaveConversation();
            RefreshConversations();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<ChatMessageViewModel> Messages { get; } = [];
    public ObservableCollection<ConversationListItem> Conversations { get; } = [];
    public string PersistenceError => _history?.SaveError ?? string.Empty;
    public bool HasPersistenceError => _history?.HasSaveError == true;
    public bool CanChooseConversation => !_generating && !_modeTransitioning && !_shuttingDown;
    public bool CanChooseModel => !_modeTransitioning && !_shuttingDown;
    public Task LoadAsync() => ConnectAsync();

    public string ModelId => _modelId;
    public RuntimeBroker Broker => _broker;

    /// <summary>Set while an app on this PC is being answered through the local server, for example "Answering Visual Studio Code…".</summary>
    public string? ExternalActivity
    {
        get => _externalActivity;
        set
        {
            if (_externalActivity == value) return;
            _externalActivity = value;
            MarkActive();
            OnPropertyChanged();
            OnPropertyChanged(nameof(ConnectionStatus));
            NotifyStateChanged();
        }
    }

    /// <summary>
    /// Gets the model ready for an app using the local server, loading it if needed, as typing does.
    /// Wait means the chat is busy and the app should try again shortly.
    /// </summary>
    public async Task<(AppReadiness Readiness, string? Reason)> PrepareForAppAsync()
    {
        MarkActive();
        if (!_allowLoad || _disposed) return (AppReadiness.Unavailable, "No model is selected in Winference. Choose one in the app first.");
        if (_shuttingDown || _shutdownFailed || _cleanupUnconfirmed)
            return (AppReadiness.Unavailable, "The model in Winference needs attention. Open Winference to check it.");
        if (_modeTransitioning || _generating || _broker.Snapshot.State is RuntimeState.Generating or RuntimeState.Stopping)
            return (AppReadiness.Wait, null);
        if (_broker.Snapshot.State == RuntimeState.Ready)
        {
            _snapshot = _broker.Snapshot;
            return (AppReadiness.Ready, null);
        }
        if (_connecting)
        {
            await AwaitOperationAsync(_connectTask);
            return (AppReadiness.Wait, null);
        }
        if (!CanConnect) return (AppReadiness.Wait, null);
        await ConnectAsync();
        _snapshot = _broker.Snapshot;
        return _snapshot.State == RuntimeState.Ready ? (AppReadiness.Ready, null)
            : (AppReadiness.Unavailable, _operationError ?? "The model couldn't load. Open Winference to check it.");
    }

    public ModelProfile Profile => _profile;
    public ConversationCompatibility? ConversationCompatibility => _conversationProfile.ConversationCompatibility;
    public bool IsReady => _snapshot.State == RuntimeState.Ready && _snapshot.Session is not null && !_cleanupUnconfirmed;
    /// <summary>False when chats are open for reading but no usable model is selected.</summary>
    public bool CanLoadModel => _allowLoad;
    public bool IsShutDown => _disposed;
    public bool IsBusy => _connecting || _generating || _modeTransitioning || _shuttingDown;
    public RuntimeSession? ActiveSession => !_cleanupUnconfirmed && _snapshot.State is RuntimeState.Ready or RuntimeState.Generating
        ? _snapshot.Session : null;
    public string ContextNotice => _contextNotice;
    public bool HasContextNotice => _contextNotice.Length > 0;

    /// <summary>Freeze user operations during preflight without stopping the current engine.</summary>
    public void SetSwitching(bool switching, string? detail = null)
    {
        _modeTransitioning = switching;
        _switchDetail = switching ? detail ?? "Checking the requested model…" : null;
        NotifyStateChanged();
    }

    /// <summary>The transition coordinator needs a failing Task, rather than a ready-looking target.</summary>
    public async Task LoadForSwitchAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IsReady) return;
        if (!CanConnect) throw new RuntimeException("TargetLoadUnavailable", "The target model cannot load while another operation is active.");
        using var cancel = cancellationToken.Register(() => _connectCancellation?.Cancel());
        await ConnectAsync();
        _snapshot = _broker.Snapshot;
        cancellationToken.ThrowIfCancellationRequested();
        if (!IsReady || !string.IsNullOrWhiteSpace(_operationError))
            throw new RuntimeException("TargetLoadFailed", _operationError ?? "The target model did not become ready. Your conversation was kept.");
    }

    public void ReportLoading(SetupProgress progress)
    {
        if (!_dispatcher.HasThreadAccess) { _dispatcher.TryEnqueue(() => ReportLoading(progress)); return; }
        _loadingDetail = progress.Message;
        OnPropertyChanged(nameof(ConnectionDetail));
    }

    public void ReportLoadFailure(string message)
    {
        _operationError = message;
        NotifyStateChanged();
    }

    public ICommand ConnectCommand { get; }
    public ICommand DisconnectCommand { get; }
    public ICommand SendCommand { get; }
    public ICommand StopCommand { get; }
    public ICommand NewChatCommand { get; }
    public ICommand RetryCommand { get; }
    public bool CanRetryReply => !_shuttingDown && !_shutdownFailed && !_modeTransitioning && !_connecting && !_generating &&
        !_cleanupUnconfirmed &&
        (_snapshot.State == RuntimeState.Ready || CanConnect) && RetryPair() is { } pair && pair.Assistant.PreviousAttempts.Count < 32;
    public string RetryActionHelp => "Retry the last question without adding another user message. The previous reply attempt is kept in saved history.";

    public string DraftMessage
    {
        get => _shell.DraftMessage;
        set => _shell.DraftMessage = value;
    }

    public bool HasConversation => Messages.Count > 0;
    public bool IsConnecting => _connecting;
    public bool IsGenerating => _generating || _snapshot.State == RuntimeState.Generating;
    public bool CanEditDraft => !_generating && !_modeTransitioning && !_shuttingDown;
    public bool IsDraftReadOnly => !CanEditDraft;
    public bool CanStopReply => (_connecting || IsGenerating) && !_shuttingDown;
    public bool CanDisconnect => !_shuttingDown && !_modeTransitioning && !_connecting && !_generating &&
        (_snapshot.State == RuntimeState.Ready || _cleanupUnconfirmed || _shutdownFailed);
    public bool CanConnect => _allowLoad && !_shuttingDown && !_shutdownFailed && !_modeTransitioning && !_connecting && !_generating && !_cleanupUnconfirmed &&
        _snapshot.State is RuntimeState.Idle or RuntimeState.Error;
    public bool CanSend => _allowLoad && !_shuttingDown && !_shutdownFailed && !_generating && _externalActivity is null &&
        (!string.IsNullOrWhiteSpace(DraftMessage) || PendingImage is not null);
    public bool CanNewChat => !_shuttingDown && !_modeTransitioning && (HasConversation || _shell.HasDraft);
    public bool HasNotice => !string.IsNullOrWhiteSpace(_operationError) || _snapshot.State == RuntimeState.Error;
    public bool HasErrorNotice => !string.IsNullOrWhiteSpace(_operationError) || _snapshot.State == RuntimeState.Error;
    public string RuntimeActionLabel => _snapshot.State == RuntimeState.Error || !string.IsNullOrWhiteSpace(_operationError) ? "Retry" : "Load model";
    public bool ShowConnectAction => _allowLoad && !_shuttingDown && !_modeTransitioning && !_connecting && !_generating &&
        _snapshot.State != RuntimeState.Ready && !_cleanupUnconfirmed;
    public bool ShowDisconnectAction => !_shuttingDown && !_modeTransitioning && !_connecting && !_generating &&
        (_snapshot.State == RuntimeState.Ready || _cleanupUnconfirmed);
    public string StopActionName => _connecting ? "Cancel model startup" : "Stop reply";
    // Send stays running for a whole reply, so one button drives two separate commands.
    // While a model loads, typed text means "send when ready"; an empty box means the button can cancel.
    public bool ComposerStops => CanStopReply && !(_connecting && CanSend);
    public bool CanUseComposerAction => CanStopReply || CanSend;
    public string ComposerActionGlyph => ComposerStops ? "\uE71A" : "\uE72A";
    public string ComposerActionName => ComposerStops ? StopActionName : "Send message";
    public bool ShowRetryReply => CanRetryReply && Messages.LastOrDefault()?.AttemptOutcome is "failed" or "interrupted" or "length";

    public string ModelStatus => _snapshot.State is RuntimeState.Ready or RuntimeState.Generating
        ? $"Ready - {_snapshot.Session?.Device ?? "device unverified"}"
        : _availability switch
        {
            { IsAvailable: true } => "Available",
            { IsAvailable: false } => "Unavailable",
            _ => "Not checked"
        };

    public string ConnectionStatus
    {
        get
        {
            if (_modeTransitioning && _switchDetail is not null) return "Switching model…";
            if (!string.IsNullOrWhiteSpace(_operationError)) return "Need attention";
            if (_snapshot.State == RuntimeState.Stopping) return "Stopping AI";
            if (_connecting) return "Warming up…";
            if (_generating) return "Writing reply…";
            if (_externalActivity is not null) return _externalActivity;
            if (_snapshot.State == RuntimeState.Ready) return "Ready";
            if (_snapshot.State == RuntimeState.Generating) return "Writing reply…";
            if (_snapshot.State == RuntimeState.Starting) return "Warming up…";
            if (_snapshot.State == RuntimeState.Stopping) return "Stopping AI";
            if (_snapshot.State == RuntimeState.Error) return "Need attention";
            return "Ready";
        }
    }

    public string ConnectionDetail
    {
        get
        {
            if (_modeTransitioning && _switchDetail is not null) return _switchDetail;
            if (!string.IsNullOrWhiteSpace(_operationError)) return _operationError;
            if (_connecting) return _loadingDetail;
            if (_snapshot.Session is { } session)
                return $"{session.Profile.ProviderModelId} - {session.EffectiveContextLength:N0}-token context.";
            if (_snapshot.State != RuntimeState.Idle && !string.IsNullOrWhiteSpace(_snapshot.Detail))
                return _snapshot.Detail;
            if (_availability is not null) return _availability.Detail;
            return "Local model is ready. Send a message to start chatting.";
        }
    }

    /// <summary>
    /// A chat with no model has nothing to stop, but must not stay subscribed once it is
    /// replaced: it would keep saving its older copy of the same conversation.
    /// </summary>
    public void DetachIfUnavailable()
    {
        if (_allowLoad || _disposed) return;
        _disposed = true;
        _broker.Changed -= Broker_Changed;
        _shell.PropertyChanged -= Shell_PropertyChanged;
        if (_features?.Media is { } detachMedia) detachMedia.Changed -= Media_Changed;
        Messages.CollectionChanged -= Messages_CollectionChanged;
        foreach (var message in Messages) message.PropertyChanged -= Message_PropertyChanged;
        if (_history is not null) _history.PropertyChanged -= History_PropertyChanged;
    }

    /// <summary>Call before the window closes; it settles requests and owned processes.</summary>
    public Task ShutdownAsync()
    {
        if (_disposed) return Task.CompletedTask;
        if (_shutdownTask is not null) return _shutdownTask;
        _shuttingDown = true;
        _connectCancellation?.Cancel();
        _generationCancellation?.Cancel();
        NotifyStateChanged();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _shutdownTask = completion.Task;
        _ = CompleteShutdownAsync(completion);
        // Idle cleanup can finish synchronously and clear _shutdownTask before
        // this method returns. Always return the task retained by this caller.
        return completion.Task;
    }

    private async Task CompleteShutdownAsync(TaskCompletionSource completion)
    {
        try
        {
            await ShutdownCoreAsync();
            completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task ShutdownCoreAsync()
    {
        try
        {
            await _broker.DisposeAsync();
            await AwaitOperationAsync(_connectTask);
            await AwaitOperationAsync(_generationTask);
            SaveConversation();
            if (_history is not null) await _history.FlushAsync();
            _disposed = true;
            _broker.Changed -= Broker_Changed;
            _shell.PropertyChanged -= Shell_PropertyChanged;
            if (_features?.Media is { } shutdownMedia) shutdownMedia.Changed -= Media_Changed;
            Messages.CollectionChanged -= Messages_CollectionChanged;
            foreach (var message in Messages) message.PropertyChanged -= Message_PropertyChanged;
            if (_history is not null) _history.PropertyChanged -= History_PropertyChanged;
            _connectCancellation?.Dispose();
            _generationCancellation?.Dispose();
            _connectCancellation = null;
            _generationCancellation = null;
        }
        catch (Exception error)
        {
            _shuttingDown = false;
            _shutdownFailed = true;
            _cleanupUnconfirmed = true;
            _operationError = SafeError(error);
            throw;
        }
        finally
        {
            _shutdownTask = null;
            if (!_disposed) NotifyStateChanged();
        }
    }

    /// <summary>Lets go of the model once it has sat unused for the timeout. The chat and draft are untouched.</summary>
    public void UnloadIfIdle(TimeSpan? timeout)
    {
        if (!IdleUnloadPolicy.ShouldUnload(_lastActivityUtc, DateTimeOffset.UtcNow, timeout, IsReady, IsBusy || _disposed)) return;
        Observe(DisconnectAsync());
    }

    private void MarkActive() => _lastActivityUtc = DateTimeOffset.UtcNow;

    /// <summary>
    /// The model wakes when someone starts typing, so most of the load is over by the time they
    /// send. A failed load waits for an explicit Retry instead of restarting on every keystroke.
    /// </summary>
    private void WakeForTyping()
    {
        if (_restoringConversation || string.IsNullOrWhiteSpace(DraftMessage)) return;
        MarkActive();
        if (CanConnect && _snapshot.State == RuntimeState.Idle && string.IsNullOrWhiteSpace(_operationError))
            Observe(ConnectAsync());
    }

    private bool IsCurrentSelection(long revision, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && revision == _selectionRevision && !_shuttingDown;

    private void Broker_Changed(object? sender, RuntimeSnapshot snapshot)
    {
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed || snapshot.Revision < _snapshot.Revision) return;
            _snapshot = snapshot;
            if (snapshot.State == RuntimeState.Error && snapshot.Detail.Contains("cleanup could not be confirmed", StringComparison.OrdinalIgnoreCase))
                _cleanupUnconfirmed = true;
            else if (snapshot.State == RuntimeState.Idle && snapshot.Detail == "AI stopped")
                _cleanupUnconfirmed = false;
            NotifyStateChanged();
        });
    }

    private void Shell_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ShellViewModel.DraftMessage))
        {
            WakeForTyping();
            SaveConversation();
            OnPropertyChanged(nameof(DraftMessage));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanUseComposerAction));
            OnPropertyChanged(nameof(ComposerStops));
            OnPropertyChanged(nameof(ComposerActionGlyph));
            OnPropertyChanged(nameof(ComposerActionName));
            OnPropertyChanged(nameof(CanNewChat));
            NotifyCommands();
        }
    }

    private void Messages_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        if (args.OldItems is not null)
            foreach (ChatMessageViewModel item in args.OldItems) item.PropertyChanged -= Message_PropertyChanged;
        if (args.NewItems is not null)
            foreach (ChatMessageViewModel item in args.NewItems) item.PropertyChanged += Message_PropertyChanged;
        OnPropertyChanged(nameof(HasConversation));
        SaveConversation();
        if (!_restoringConversation) RefreshConversations();
        NotifyCommands();
        UpdateLatestReply();
    }

    // Display-only properties don't need saving.
    private void Message_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ChatMessageViewModel.Text) or nameof(ChatMessageViewModel.Status) or nameof(ChatMessageViewModel.IsContextEligible))
            SaveConversation();
    }

    /// <summary>Marks the newest reply, which is the only one that can be regenerated.</summary>
    private void UpdateLatestReply()
    {
        var latest = Messages.LastOrDefault(item => item.IsAssistant);
        foreach (var message in Messages) message.IsLatestReply = ReferenceEquals(message, latest) && CanRetryReply;
        foreach (var message in Messages) message.CanEdit = message.IsUser && !_generating && !_shuttingDown && _allowLoad;
    }

    /// <summary>
    /// Puts a sent message back in the draft so it can be changed and sent again. That message and
    /// everything after it are removed from the chat. Returns false if nothing changed.
    /// </summary>
    public bool EditMessage(ChatMessageViewModel message)
    {
        if (_generating || _shuttingDown || !_allowLoad || !message.IsUser) return false;
        var index = Messages.IndexOf(message);
        if (index < 0) return false;
        for (var i = Messages.Count - 1; i >= index; i--) Messages.RemoveAt(i);
        DraftMessage = message.DisplayText;
        // Its picture goes back with it, ready to send again.
        if (message.ImageRelativePath is { } picture && SupportsImages) PendingImage = picture;
        SaveConversation();
        NotifyStateChanged();
        return true;
    }

    /// <summary>How many messages an edit of this message would remove after it.</summary>
    public int MessagesAfter(ChatMessageViewModel message) => Math.Max(0, Messages.Count - Messages.IndexOf(message) - 1);

    /// <summary>The open chat as Markdown, for saving to a file.</summary>
    public string ExportMarkdown()
    {
        var title = _history?.Workspace.Conversations.FirstOrDefault(item => item.Id == _conversationId)?.Title ?? "Chat";
        var builder = new System.Text.StringBuilder();
        builder.Append("# ").AppendLine(title).AppendLine();
        builder.Append("*Exported from Winference on ").Append(DateTimeOffset.Now.ToString("d MMMM yyyy, HH:mm")).AppendLine("*").AppendLine();
        if (Attachments.Count > 0)
            builder.Append("Attached documents: ").AppendLine(string.Join(", ", Attachments.Select(item => item.FileName))).AppendLine();
        foreach (var message in Messages)
        {
            builder.Append("## ").AppendLine(message.IsUser ? "You" : message.SpeakerLabel).AppendLine();
            var text = message.DisplayText.Trim();
            if (message.ImageRelativePath is { } image) text = $"[Generated image: {image}]\n\n" + text;
            builder.AppendLine(text.Length > 0 ? text : "*(" + (message.Status.Length > 0 ? message.Status : "empty") + ")*").AppendLine();
        }
        return builder.ToString();
    }

    public string ExportFileName
    {
        get
        {
            var title = _history?.Workspace.Conversations.FirstOrDefault(item => item.Id == _conversationId)?.Title ?? "Chat";
            var safe = new string(title.Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? ' ' : c).ToArray()).Trim();
            return (safe.Length == 0 ? "Chat" : safe[..Math.Min(60, safe.Length)]) + ".md";
        }
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(IsConnecting));
        OnPropertyChanged(nameof(IsGenerating));
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(ActiveSession));
        OnPropertyChanged(nameof(CanEditDraft));
        OnPropertyChanged(nameof(IsDraftReadOnly));
        OnPropertyChanged(nameof(CanStopReply));
        OnPropertyChanged(nameof(CanDisconnect));
        OnPropertyChanged(nameof(CanConnect));
        OnPropertyChanged(nameof(CanSend));
        OnPropertyChanged(nameof(CanNewChat));
        OnPropertyChanged(nameof(CanRetryReply));
        OnPropertyChanged(nameof(CanChooseConversation));
        OnPropertyChanged(nameof(CanChooseModel));
        OnPropertyChanged(nameof(CanAttach));
        OnPropertyChanged(nameof(CanRemoveAttachment));
        OnPropertyChanged(nameof(CanDictate));
        OnPropertyChanged(nameof(CanStartImage));
        OnPropertyChanged(nameof(HasNotice));
        OnPropertyChanged(nameof(HasErrorNotice));
        OnPropertyChanged(nameof(RuntimeActionLabel));
        OnPropertyChanged(nameof(ShowConnectAction));
        OnPropertyChanged(nameof(ShowDisconnectAction));
        OnPropertyChanged(nameof(StopActionName));
        OnPropertyChanged(nameof(CanUseComposerAction));
        OnPropertyChanged(nameof(ComposerStops));
        OnPropertyChanged(nameof(ComposerActionGlyph));
        OnPropertyChanged(nameof(ComposerActionName));
        OnPropertyChanged(nameof(ShowRetryReply));
        OnPropertyChanged(nameof(ModelStatus));
        OnPropertyChanged(nameof(ConnectionStatus));
        OnPropertyChanged(nameof(ConnectionDetail));
        NotifyCommands();
    }

    private void NotifyCommands()
    {
        UpdateLatestReply();
        if (ConnectCommand is AsyncCommand connect) connect.NotifyCanExecuteChanged();
        if (DisconnectCommand is AsyncCommand disconnect) disconnect.NotifyCanExecuteChanged();
        if (SendCommand is AsyncCommand send) send.NotifyCanExecuteChanged();
        if (StopCommand is AsyncCommand stop) stop.NotifyCanExecuteChanged();
        if (NewChatCommand is AsyncCommand newChat) newChat.NotifyCanExecuteChanged();
        if (RetryCommand is AsyncCommand retry) retry.NotifyCanExecuteChanged();
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static string SafeError(Exception error) => error is RuntimeException runtimeError
        ? runtimeError.Message
        : "AI could not complete the operation. Check the model and runtime, then try again.";

    private void HandleCommandFailure(Exception error)
    {
        _operationError = SafeError(error);
        _cleanupUnconfirmed = error is RuntimeException { Code: "CleanupUnconfirmed" } ||
            _operationError.Contains("cleanup could not be confirmed", StringComparison.OrdinalIgnoreCase);
        NotifyStateChanged();
    }

    private static async Task AwaitOperationAsync(Task? task)
    {
        if (task is null) return;
        try { await task; }
        catch (OperationCanceledException) { }
        catch (RuntimeException) { }
    }

}
