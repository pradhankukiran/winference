using System.ComponentModel;
using Winference.Core.Chat;
using Winference.Core.Models;

namespace Winference.App.ViewModels;

public sealed partial class ChatViewModel
{
    public ConversationListItem? SelectedConversation
    {
        get => _selectedConversation;
        set
        {
            if (value is null || _restoringConversation || value.Id == _conversationId) return;
            if (!CanChooseConversation)
            {
                // WinUI ignores a source refresh inside its own two-way update.
                _dispatcher.TryEnqueue(() => OnPropertyChanged(nameof(SelectedConversation)));
                return;
            }
            var saved = _history?.Workspace.Conversations.FirstOrDefault(item => item.Id == value.Id);
            if (saved is null) return;
            SaveConversation();
            RestoreConversation(saved);
            SaveConversation();
            RefreshConversations();
        }
    }

    public void RenameConversation(Guid id, string title)
    {
        if (_history?.Rename(id, title) == true) RefreshConversations();
    }

    /// <summary>Removes a chat. Deleting the open one moves to the next, or to a new empty chat.</summary>
    public void DeleteConversation(Guid id)
    {
        if (_history is null || !CanChooseConversation) return;
        var wasOpen = id == _conversationId;
        if (!_history.Delete(id)) return;
        _features?.Attachments.DeleteConversation(id);
        if (_features is not null)
        {
            try
            {
                var images = System.IO.Path.Combine(_features.ImagesRoot, id.ToString("N"));
                if (System.IO.Directory.Exists(images)) System.IO.Directory.Delete(images, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        if (wasOpen)
        {
            var next = _history.Workspace.Conversations.FirstOrDefault(item => item.Id == _history.Workspace.ActiveConversationId)
                ?? ConversationSession.New(_modelId, _conversationProfile);
            RestoreConversation(next);
            SaveConversation();
        }
        RefreshConversations();
        NotifyStateChanged();
    }

    private void History_PropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        OnPropertyChanged(nameof(PersistenceError));
        OnPropertyChanged(nameof(HasPersistenceError));
    }

    private void SaveConversation()
    {
        if (_history is null || _restoringConversation || _conversationId == Guid.Empty) return;
        var firstQuestion = Messages.FirstOrDefault(item => item.IsUser)?.Text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        // A name the user chose stays; otherwise the first question names the chat.
        var existing = _history.Workspace.Conversations.FirstOrDefault(item => item.Id == _conversationId);
        var customTitle = existing?.HasCustomTitle == true;
        var title = customTitle ? existing!.Title
            : string.IsNullOrWhiteSpace(firstQuestion) ? "New chat" : firstQuestion[..Math.Min(64, firstQuestion.Length)];
        _history.Update(new(_conversationId, _modelId, _profile.ProfileId, _profile.ArtifactId,
            title, DateTimeOffset.UtcNow, DraftMessage,
            Messages.Select(item => new SavedChatMessage(item.Id, item.IsUser ? "user" : "assistant",
                item.Text, item.Status, item.IsContextEligible, item.OriginModelId, item.OriginProfileId,
                item.OriginArtifactId, item.OriginModelName, item.OriginMode, item.TurnId,
                item.AttemptId, item.AttemptOutcome, item.PreviousAttempts)).ToArray(),
            _conversationProfile.ConversationCompatibility, customTitle));
    }

    private void RestoreConversation(SavedConversation conversation)
    {
        _restoringConversation = true;
        try
        {
            foreach (var message in Messages) message.PropertyChanged -= Message_PropertyChanged;
            Messages.Clear();
            _conversationId = conversation.Id;
            Guid? lastUserId = null;
            foreach (var saved in conversation.Messages)
            {
                var isUser = saved.Role == "user";
                if (isUser) lastUserId = saved.Id;
                Messages.Add(new(saved.Role == "user" ? ChatSpeaker.User : ChatSpeaker.Assistant, saved.Text)
                {
                    Id = saved.Id, Status = saved.Status, IsContextEligible = saved.IsContextEligible,
                    TurnId = saved.TurnId ?? lastUserId,
                    AttemptId = isUser ? null : saved.AttemptId ?? saved.Id,
                    AttemptOutcome = isUser ? null : saved.AttemptOutcome ??
                        (saved.IsContextEligible ? "completed" : saved.Status == "Stopped" ? "stopped" : "interrupted"),
                    OriginModelId = isUser ? null : saved.OriginModelId ?? conversation.ModelId,
                    OriginProfileId = isUser ? null : saved.OriginProfileId ?? conversation.ProfileId,
                    OriginArtifactId = isUser ? null : saved.OriginArtifactId ?? conversation.ArtifactId,
                    OriginModelName = saved.OriginModelName ?? (_allowLoad && !isUser && conversation.ModelId == _modelId ? _shell.ModelName : null),
                    OriginMode = saved.OriginMode ?? (!isUser && conversation.ProfileId == _profile.ProfileId &&
                        conversation.ArtifactId == _profile.ArtifactId ? _profile.ExecutionMode : null),
                    PreviousAttempts = saved.PreviousAttempts ?? []
                });
            }
            _contextNotice = ModelChangeNotice(conversation);
            DraftMessage = conversation.Draft;
            ReloadAttachments();
        }
        finally { _restoringConversation = false; }
        OnPropertyChanged(nameof(HasConversation));
        OnPropertyChanged(nameof(CanNewChat));
        OnPropertyChanged(nameof(ShowRetryReply));
        OnPropertyChanged(nameof(ContextNotice));
        OnPropertyChanged(nameof(HasContextNotice));
        NotifyCommands();
    }

    /// <summary>Says so when this chat's earlier replies came from a different model.</summary>
    private string ModelChangeNotice(SavedConversation conversation)
    {
        var last = Messages.LastOrDefault(item => item.IsAssistant && item.OriginModelId is not null);
        if (!_allowLoad || !ConversationSession.ModelChanged(last?.OriginModelId, _modelId,
            conversation.ConversationCompatibility, _conversationProfile.ConversationCompatibility)) return string.Empty;
        return $"Earlier replies came from {(last!.OriginModelName is { } name ? ModelNames.Clean(name) : "another model")}. {_shell.ModelName} reads them as plain text, so its answers may differ.";
    }

    public string ConversationQuery
    {
        get => _conversationQuery;
        set
        {
            if (_conversationQuery == value) return;
            _conversationQuery = value ?? string.Empty;
            RefreshConversations();
        }
    }

    private void RefreshConversations()
    {
        if (_history is null || _restoringConversation) return;
        _restoringConversation = true;
        try
        {
            var entries = _history.Search(_conversationQuery)
                .Select(item => new ConversationListItem(item.Id, item.Title)).ToArray();
            // Keep item identity stable while text streams; native ComboBox selection then stays stable too.
            if (!Conversations.SequenceEqual(entries))
            {
                Conversations.Clear();
                foreach (var entry in entries) Conversations.Add(entry);
            }
            _selectedConversation = Conversations.FirstOrDefault(item => item.Id == _conversationId);
            OnPropertyChanged(nameof(SelectedConversation));
        }
        finally { _restoringConversation = false; }
    }

}
