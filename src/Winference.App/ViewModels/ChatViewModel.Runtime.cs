using System.Windows.Input;
using Winference.Core.Chat;
using Winference.Core.Runtime;

namespace Winference.App.ViewModels;

public sealed partial class ChatViewModel
{
    private async Task ConnectAsync()
    {
        if (!CanConnect) return;
        var selectionRevision = _selectionRevision;
        var cancellation = new CancellationTokenSource();
        _connectCancellation = cancellation;
        _connectTask = ConnectCoreAsync(selectionRevision, cancellation.Token);
        await _connectTask;
    }

    private async Task ConnectCoreAsync(long selectionRevision, CancellationToken cancellationToken)
    {
        _connecting = true;
        _operationError = null;
        NotifyStateChanged();

        try
        {
            if (_activateRuntime is not null)
            {
                await _activateRuntime(cancellationToken);
                _availability = new(true, $"The selected model is ready on {_broker.Snapshot.Session?.Device ?? "its selected device"}.");
            }
            else
            {
                var availability = await _broker.DiscoverAsync(_profile, cancellationToken);
                if (!IsCurrentSelection(selectionRevision, cancellationToken)) return;
                _availability = availability;
                if (!availability.IsAvailable)
                {
                    _operationError = availability.Detail;
                    return;
                }
                await _broker.StartAsync(_profile, cancellationToken);
            }
            if (!IsCurrentSelection(selectionRevision, cancellationToken))
            {
                await _broker.StopAsync();
                return;
            }

            _operationError = null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Mode changes and close cancel this operation intentionally.
        }
        catch (Exception error)
        {
            _operationError = SafeError(error);
            _cleanupUnconfirmed = error is RuntimeException { Code: "CleanupUnconfirmed" } ||
                _operationError.Contains("cleanup could not be confirmed", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            MarkActive();
            _connecting = false;
            if (_connectCancellation?.Token == cancellationToken)
            {
                _connectCancellation.Dispose();
                _connectCancellation = null;
            }
            NotifyStateChanged();
        }
    }

    /// <summary>Joins a load already running, such as the reload after Stop, instead of giving up on it.</summary>
    private async Task EnsureLoadedAsync()
    {
        if (_connecting) await AwaitOperationAsync(_connectTask);
        else await ConnectAsync();
        _snapshot = _broker.Snapshot;
    }

    /// <summary>
    /// An engine that cannot end a reply in place is taken down, because an abandoned request
    /// cannot be proven stopped. Reloading straight away keeps Stop meaning "end this reply".
    /// </summary>
    private void ReloadAfterStop()
    {
        _snapshot = _broker.Snapshot;
        NotifyStateChanged();
        if (_allowLoad && !_disposed && !_shuttingDown && !_modeTransitioning) Observe(ConnectAsync());
    }

    private async void Observe(Task task)
    {
        try { await task; }
        catch (Exception error) { HandleCommandFailure(error); }
    }

    private async Task StopReplyAsync()
    {
        if (_connecting)
        {
            _connectCancellation?.Cancel();
            await _broker.StopAsync();
            await AwaitOperationAsync(_connectTask);
            NotifyStateChanged();
            return;
        }
        _generationCancellation?.Cancel();
        await AwaitOperationAsync(_generationTask);
        if (StoppedInPlace()) return;
        await _broker.StopAsync();
        ReloadAfterStop();
    }

    /// <summary>True when the engine ended the reply itself and the model is still loaded, so nothing needs reloading.</summary>
    private bool StoppedInPlace()
    {
        if (!_broker.KeepsModelOnCancel || _broker.Snapshot.State != RuntimeState.Ready) return false;
        _snapshot = _broker.Snapshot;
        NotifyStateChanged();
        return true;
    }

    private async Task DisconnectAsync()
    {
        _connectCancellation?.Cancel();
        _generationCancellation?.Cancel();
        await _broker.StopAsync();
        await AwaitOperationAsync(_connectTask);
        await AwaitOperationAsync(_generationTask);
        _operationError = null;
        NotifyStateChanged();
    }

    private async Task NewChatAsync()
    {
        var stopped = _generating;
        if (stopped)
        {
            _generationCancellation?.Cancel();
            await AwaitOperationAsync(_generationTask);
            if (!StoppedInPlace()) await _broker.StopAsync();
        }

        ++_selectionRevision;
        SaveConversation();
        RestoreConversation(ConversationSession.New(_modelId, _conversationProfile));
        SaveConversation();
        RefreshConversations();
        if (_allowLoad) _operationError = null;
        if (stopped) ReloadAfterStop();
        else NotifyStateChanged();
    }

    private sealed class AsyncCommand(Func<Task> execute, Func<bool> canExecute, Action<Exception> onError) : ICommand
    {
        private bool _executing;
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) => !_executing && canExecute();
        public async void Execute(object? parameter)
        {
            if (!CanExecute(parameter)) return;
            _executing = true;
            NotifyCanExecuteChanged();
            try { await execute(); }
            catch (Exception error) { onError(error); }
            finally
            {
                _executing = false;
                NotifyCanExecuteChanged();
            }
        }
        public void NotifyCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
