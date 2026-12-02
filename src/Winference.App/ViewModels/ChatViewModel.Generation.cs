using Winference.Core.Chat;
using Winference.Core.Rag;
using Winference.Core.Runtime;
using Winference.Core.Tools;

namespace Winference.App.ViewModels;

public sealed partial class ChatViewModel
{
    private async Task SendAsync()
    {
        if (!CanSend) return;
        MarkActive();
        var prompt = DraftMessage;
        DraftMessage = string.Empty;

        if (prompt.StartsWith(ImageCommand.TrimEnd(), StringComparison.OrdinalIgnoreCase) && HasImageAddon)
        {
            var description = prompt[ImageCommand.TrimEnd().Length..].Trim();
            if (description.Length == 0) { DraftMessage = ImageCommand; return; }
            var cancellation = new CancellationTokenSource();
            _generationCancellation = cancellation;
            _generationTask = CreateImageAsync(_selectionRevision, _conversationId, prompt, description, cancellation.Token);
            await _generationTask;
            return;
        }

        var image = SupportsImages ? _pendingImage : null;
        if (image is not null && string.IsNullOrWhiteSpace(prompt)) prompt = "Describe this picture.";
        if (!IsReady)
        {
            await EnsureLoadedAsync();
            if (!IsReady || !string.IsNullOrWhiteSpace(_operationError))
            {
                DraftMessage = prompt == "Describe this picture." && image is not null ? string.Empty : prompt;
                return;
            }
        }
        if (image is not null) { _pendingImage = null; PendingImage = null; }
        await BeginRequestAsync(prompt, retry: false, image);
    }

    private async Task RetryAsync()
    {
        if (!CanRetryReply || RetryPair() is not { } pair) return;
        if (!IsReady)
        {
            await EnsureLoadedAsync();
            if (!IsReady || !string.IsNullOrWhiteSpace(_operationError)) return;
        }
        await BeginRequestAsync(pair.User.DisplayText, retry: true, SupportsImages ? pair.User.ImageRelativePath : null);
    }

    private (ChatMessageViewModel User, ChatMessageViewModel Assistant)? RetryPair() =>
        Messages.Count >= 2 && Messages[^2].IsUser && Messages[^1].IsAssistant
            ? (Messages[^2], Messages[^1]) : null;

    private async Task BeginRequestAsync(string prompt, bool retry, string? image = null)
    {
        var cancellation = new CancellationTokenSource();
        _generationCancellation = cancellation;
        _generationTask = SendCoreAsync(_selectionRevision, _conversationId, Guid.NewGuid(), prompt, retry, cancellation.Token, image);
        await _generationTask;
    }

    private IReadOnlyList<ChatMessage> CompletedHistory(int beforeIndex)
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i + 1 < beforeIndex; i++)
        {
            var user = Messages[i];
            var assistant = Messages[i + 1];
            if (!user.IsUser || !assistant.IsAssistant) continue;
            // An unanswered tool request in history invites the model to invent its result.
            if (user.IsContextEligible && assistant.IsContextEligible &&
                !string.IsNullOrWhiteSpace(user.Text) && !string.IsNullOrWhiteSpace(assistant.Text) &&
                !ToolExecutionBroker.LooksLikeToolCall(assistant.Text))
            {
                // Earlier pictures aren't sent again; their messages keep only their words.
                history.Add(new("user", user.DisplayText));
                history.Add(new("assistant", assistant.DisplayText));
            }
            i++;
        }
        return history;
    }

    private ChatMessageViewModel NewAssistant(Guid turnId, Guid attemptId, IReadOnlyList<SavedChatAttempt>? previous = null) =>
        new(ChatSpeaker.Assistant)
        {
            TurnId = turnId, AttemptId = attemptId, AttemptOutcome = "running", Status = "Thinking…",
            OriginModelId = _modelId, OriginProfileId = _profile.ProfileId, OriginArtifactId = _profile.ArtifactId,
            OriginModelName = _shell.ModelName, OriginMode = _profile.ExecutionMode,
            PreviousAttempts = previous ?? []
        };

    private async Task SendCoreAsync(long selectionRevision, Guid conversationId, Guid attemptId,
        string prompt, bool retry, CancellationToken cancellationToken, string? image = null)
    {
        _generating = true;
        _activeAttemptId = attemptId;
        _operationError = null;
        NotifyStateChanged();
        GenerationEvent? terminal = null;
        ChatMessageViewModel? userTurn = null;
        ChatMessageViewModel? assistantTurn = null;
        bool Current() => selectionRevision == _selectionRevision && conversationId == _conversationId &&
            _activeAttemptId == attemptId && !_shuttingDown;

        try
        {
            var pair = retry ? RetryPair() : null;
            if (retry && pair is null) return;
            var toolsOn = _features is not null && _features.ToolsEnabled() && _features.Tools.RegisteredTools.Count > 0;
            IReadOnlyList<ChatMessage> history = CompletedHistory(retry ? Messages.Count - 2 : Messages.Count);
            if (await BuildSystemPromptAsync(prompt, toolsOn, cancellationToken) is { } system)
                history = (ChatMessage[])[new("system", system), .. history];
            var imageBytes = ReadImage(image);
            if (image is not null && imageBytes is null)
                throw new RuntimeException("InvalidImage", "The picture for this message is missing. Attach it again.");
            var imageTokens = imageBytes is null ? 0 : ChatImage.TokenBudget;
            var context = await ContextWindowPolicy.SelectAsync(history, prompt, _profile.ContextLength,
                _profile.MaxOutputTokens, async (messages, token) =>
                {
                    var count = await _broker.CountPromptTokensAsync(messages, token);
                    return imageTokens == 0 ? count : new(count.Tokens + imageTokens, false);
                }, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (!Current()) return;
            _contextNotice = context.ExcludedExchanges > 0
                ? $"{context.ExcludedExchanges} earlier exchange(s) are outside this reply's context. The full conversation is saved."
                : string.Empty;
            if (!context.IsExact)
                _contextNotice += (_contextNotice.Length > 0 ? " " : string.Empty) +
                    "This model uses a conservative context estimate.";
            if (_documentNotice.Length > 0)
                _contextNotice += (_contextNotice.Length > 0 ? " " : string.Empty) + _documentNotice;
            OnPropertyChanged(nameof(ContextNotice));
            OnPropertyChanged(nameof(HasContextNotice));

            if (pair is { } previous)
            {
                userTurn = previous.User;
                var old = previous.Assistant;
                var archived = new SavedChatAttempt(old.AttemptId ?? old.Id, old.Text, old.Status,
                    old.AttemptOutcome ?? (old.IsContextEligible ? "completed" : "interrupted"),
                    old.OriginModelId, old.OriginProfileId, old.OriginArtifactId, old.OriginModelName, old.OriginMode);
                assistantTurn = NewAssistant(userTurn.Id, attemptId, old.PreviousAttempts.Append(archived).ToArray());
                userTurn.IsContextEligible = false;
                Messages[^1] = assistantTurn;
            }
            else
            {
                var turnId = Guid.NewGuid();
                var shown = image is null ? prompt : ChatMessageViewModel.ImageMarker(image) + "\n\n" + prompt;
                userTurn = new(ChatSpeaker.User, shown) { Id = turnId, TurnId = turnId };
                assistantTurn = NewAssistant(turnId, attemptId);
                Messages.Add(userTurn);
                Messages.Add(assistantTurn);
            }

            var messages = context.Messages.ToList();
            if (imageBytes is not null) messages[^1] = messages[^1] with { Images = (ChatImage[])[new ChatImage("image/jpeg", imageBytes)] };
            var historyStart = messages.Count > 0 && messages[0].Role == "system" ? 1 : 0;
            var historyPairs = (messages.Count - historyStart - 1) / 2;
            var toolNotes = string.Empty;
            var unreadableTool = false;
            for (var round = 0; ; ++round)
            {
                terminal = null;
                var reply = new System.Text.StringBuilder();
                var clock = System.Diagnostics.Stopwatch.StartNew();
                TimeSpan? firstToken = null;
                var deltas = 0;
                GenerationUsage? usage = null;
                var temperature = _features?.Temperature() ?? ResponseStyles.DefaultTemperature;
                var meter = _features?.Meter;
                meter?.Begin();
                // No fixed cap: the profile's limit is kept free, and the reply may use the rest of the context.
                try
                {
                    await foreach (var item in _broker.GenerateAsync(messages, null, cancellationToken, temperature))
                    {
                        if (!Current()) break;
                        if (item.Kind is GenerationEventKind.TextDelta or GenerationEventKind.ReasoningDelta) meter?.Tick();
                        switch (item.Kind)
                        {
                            case GenerationEventKind.TextDelta:
                                assistantTurn.Status = string.Empty;
                                firstToken ??= clock.Elapsed;
                                deltas++;
                                reply.Append(item.Text);
                                assistantTurn.Text += item.Text ?? string.Empty;
                                break;
                            case GenerationEventKind.ReasoningDelta:
                                firstToken ??= clock.Elapsed;
                                deltas++;
                                assistantTurn.Reasoning += item.Text ?? string.Empty;
                                break;
                            case GenerationEventKind.Usage:
                                usage = item.Usage;
                                break;
                            case GenerationEventKind.Completed:
                            case GenerationEventKind.Cancelled:
                            case GenerationEventKind.Failed:
                                terminal = item;
                                break;
                        }
                        if (terminal is not null) break;
                    }
                }
                finally { meter?.End(); }

                if (!Current()) return;
                if (firstToken is { } first && terminal?.Kind == GenerationEventKind.Completed)
                {
                    assistantTurn.Stats = ReplyStats.Describe(usage, deltas, clock.Elapsed - first, first, _broker.Snapshot.Session);
                    // Short replies time poorly, so only longer ones count towards the model's measured speed.
                    if ((usage?.CompletionTokens ?? deltas) >= 32 && ReplyStats.Rate(usage, deltas, clock.Elapsed - first) is { } rate)
                        _features?.RecordSpeed?.Invoke(_modelId, rate);
                }
                // A tool request ends this round. Its result goes back to the model as the next message.
                if (!toolsOn || terminal?.Kind != GenerationEventKind.Completed) break;
                var call = round < MaxToolRounds ? _features!.Tools.ParseToolCall(reply.ToString()) : null;
                if (call is null)
                {
                    // A request that can't be run must not look like an answer, or later turns build on it.
                    unreadableTool = ToolExecutionBroker.LooksLikeToolCall(reply.ToString());
                    break;
                }
                var outcome = await RunToolAsync(call, assistantTurn, cancellationToken);
                if (!Current()) return;
                toolNotes += outcome.Note + "\n\n";
                assistantTurn.Text = toolNotes;
                assistantTurn.Status = "Thinking…";
                messages.Add(new("assistant", reply.ToString().Trim()));
                messages.Add(new("user", outcome.Message));
                // Older exchanges make room for the tool result before giving up.
                while (!await FitsContextAsync(messages, cancellationToken))
                {
                    if (historyPairs == 0)
                        throw new RuntimeException("context_exceeded", "The tool result is too long for this model. Try a smaller file or folder.");
                    messages.RemoveRange(historyStart, 2);
                    --historyPairs;
                }
            }
            if (unreadableTool)
            {
                assistantTurn.Text = toolNotes + "*The model tried to use a tool but wrote the request in a way Winference couldn't follow, so nothing ran.*";
                assistantTurn.AttemptOutcome = "failed";
                assistantTurn.Status = "Tool request not understood. Retry, or try a larger model.";
                _operationError = null;
                if (!retry && string.Equals(DraftMessage, prompt, StringComparison.Ordinal)) DraftMessage = string.Empty;
            }
            else if (terminal?.Kind == GenerationEventKind.Completed && terminal.FinishReason != "length" &&
                !string.IsNullOrWhiteSpace(assistantTurn.Text))
            {
                userTurn.IsContextEligible = true;
                assistantTurn.IsContextEligible = true;
                assistantTurn.AttemptOutcome = "completed";
                assistantTurn.Status = string.Empty;
                if (!retry && string.Equals(DraftMessage, prompt, StringComparison.Ordinal)) DraftMessage = string.Empty;
                _operationError = null;
            }
            else if (terminal?.Kind == GenerationEventKind.Cancelled || cancellationToken.IsCancellationRequested)
            {
                assistantTurn.AttemptOutcome = "stopped";
                assistantTurn.Status = "Stopped";
                _operationError = null;
            }
            else if (terminal?.Kind == GenerationEventKind.Completed && terminal.FinishReason == "length")
            {
                assistantTurn.AttemptOutcome = "length";
                assistantTurn.Status = "Reply limit reached";
                _operationError = null;
                _contextNotice += (_contextNotice.Length > 0 ? " " : string.Empty) +
                    "The reply reached its length limit. You can ask a follow-up or retry.";
                OnPropertyChanged(nameof(ContextNotice));
                OnPropertyChanged(nameof(HasContextNotice));
                if (!retry && string.Equals(DraftMessage, prompt, StringComparison.Ordinal)) DraftMessage = string.Empty;
            }
            else
            {
                assistantTurn.AttemptOutcome = "failed";
                assistantTurn.Status = "Interrupted";
                _operationError = terminal?.Error ?? "The reply ended before it completed. Try loading the model again.";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (assistantTurn is not null)
            {
                assistantTurn.AttemptOutcome = "stopped";
                assistantTurn.Status = "Stopped";
            }
        }
        catch (Exception error)
        {
            if (assistantTurn is not null)
            {
                assistantTurn.AttemptOutcome = "failed";
                assistantTurn.Status = "Interrupted";
            }
            if (Current()) _operationError = SafeError(error);
        }
        finally
        {
            if (assistantTurn is { AttemptOutcome: "running" })
            {
                assistantTurn.AttemptOutcome = "interrupted";
                assistantTurn.Status = "Interrupted";
            }
            if (_activeAttemptId == attemptId)
            {
                MarkActive();
                _activeAttemptId = null;
                _generating = false;
                SaveConversation();
                RefreshConversations();
                if (_generationCancellation is not null)
                {
                    _generationCancellation.Dispose();
                    _generationCancellation = null;
                }
                NotifyStateChanged();
            }
        }
    }

    /// <summary>
    /// Creates a picture with the image add-on. The chat model isn't needed, and the
    /// turn is kept out of later prompts because the model can't see images.
    /// </summary>
    private async Task CreateImageAsync(long selectionRevision, Guid conversationId, string prompt, string description, CancellationToken cancellationToken)
    {
        var attemptId = Guid.NewGuid();
        _generating = true;
        _activeAttemptId = attemptId;
        _operationError = null;
        NotifyStateChanged();
        var turnId = Guid.NewGuid();
        var userTurn = new ChatMessageViewModel(ChatSpeaker.User, prompt) { Id = turnId, TurnId = turnId };
        var assistantTurn = NewAssistant(turnId, attemptId);
        assistantTurn.Status = "Creating the image… the first one takes longer while the engine loads.";
        Messages.Add(userTurn);
        Messages.Add(assistantTurn);
        try
        {
            var media = _features!.Media!;
            var model = media.ActiveModel(Winference.Core.Media.MediaKind.Image)
                ?? throw new RuntimeException("image_unavailable", "Get an image add-on in Settings first.");
            var png = await media.Service.GenerateImageAsync(model, description, cancellationToken);
            if (selectionRevision != _selectionRevision || conversationId != _conversationId) return;
            var relative = System.IO.Path.Combine(conversationId.ToString("N"), attemptId.ToString("N") + ".png");
            var path = System.IO.Path.Combine(_features.ImagesRoot, relative);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            await System.IO.File.WriteAllBytesAsync(path, png, CancellationToken.None);
            assistantTurn.Text = ChatMessageViewModel.ImageMarker(relative) + "\n\n*" + description.Replace("*", "") + "*";
            assistantTurn.AttemptOutcome = "completed";
            assistantTurn.Status = string.Empty;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            assistantTurn.AttemptOutcome = "stopped";
            assistantTurn.Status = "Stopped";
        }
        catch (Exception error) when (error is RuntimeException or IOException or UnauthorizedAccessException)
        {
            assistantTurn.AttemptOutcome = "failed";
            assistantTurn.Status = "Image not created";
            _operationError = error is RuntimeException runtime ? runtime.Message : "The image couldn't be saved. Check Winference's storage access.";
        }
        finally
        {
            if (_activeAttemptId == attemptId)
            {
                _activeAttemptId = null;
                _generating = false;
                SaveConversation();
                RefreshConversations();
                _generationCancellation?.Dispose();
                _generationCancellation = null;
                NotifyStateChanged();
            }
        }
    }

    /// <summary>
    /// Tool instructions and document excerpts for this message, sized so the message and some
    /// history still fit. Returns null when there is nothing to add.
    /// </summary>
    private async Task<string?> BuildSystemPromptAsync(string prompt, bool toolsOn, CancellationToken cancellationToken)
    {
        _documentNotice = string.Empty;
        var instructions = _features?.Instructions().Trim() ?? string.Empty;
        var toolPrompt = toolsOn ? _features!.Tools.GenerateToolPrompt().Trim() : string.Empty;
        var fixedPart = string.Join("\n\n", new[] { instructions, toolPrompt }.Where(part => part.Length > 0));
        if (_documents.ChunkCount == 0) return fixedPart.Length > 0 ? fixedPart : null;
        var queryVector = await PrepareSearchAsync(prompt, cancellationToken);

        var target = (_profile.ContextLength - _profile.MaxOutputTokens) * 6 / 10;
        var wholeChars = _documents.Documents.Sum(document => document.Chunks.Sum(chunk => chunk.Content.Length));
        var maxChars = Math.Min(48_000, Math.Max(800, target * 4));
        for (var attempt = 0; attempt < 8 && maxChars >= 400; ++attempt, maxChars = maxChars * 2 / 3)
        {
            var excerpts = _documents.BuildContextPrompt(prompt, maxChars, queryVector);
            if (excerpts.Length == 0) continue;
            var system = fixedPart.Length > 0 ? fixedPart + "\n\n" + excerpts : excerpts;
            var count = await _broker.CountPromptTokensAsync((ChatMessage[])[new("system", system), new("user", prompt)], cancellationToken);
            if (count.Tokens > target) continue;
            if (wholeChars > maxChars)
                _documentNotice = "Your documents are longer than this model can read at once, so each reply uses the parts that best match your message.";
            return system;
        }
        _documentNotice = "Your documents didn't fit in this model's context, so this reply doesn't use them. Try a shorter message or a model with a larger context.";
        return fixedPart.Length > 0 ? fixedPart : null;
    }

    /// <summary>
    /// With a search add-on installed, makes sure every document has embeddings, then embeds
    /// the question. Returns null, and keyword search is used, if that isn't possible.
    /// </summary>
    private async Task<float[]?> PrepareSearchAsync(string prompt, CancellationToken cancellationToken)
    {
        if (_features?.Media is not { } media || media.ActiveModel(Winference.Core.Media.MediaKind.Embeddings) is not { } model) return null;
        var addon = Winference.Core.Media.MediaAddons.Find(model)!;
        try
        {
            foreach (var document in _documents.Documents) await EmbedDocumentAsync(document, model, cancellationToken);
            var question = prompt.Length > 2000 ? prompt[..2000] : prompt;
            return (await media.Service.EmbedAsync(model, (string[])[addon.QueryPrefix + question], cancellationToken))[0];
        }
        catch (RuntimeException error)
        {
            Winference.App.Diagnostics.AppDiagnostics.WriteException("documents.search.failed", error);
            _documentNotice = "Search by meaning wasn't available for this reply, so your documents were matched by keywords.";
            return null;
        }
    }

    /// <summary>Loads saved embeddings for a document, or computes and saves them.</summary>
    private async Task EmbedDocumentAsync(LocalDocument document, string model, CancellationToken cancellationToken)
    {
        if (_embeddedWith != model)
        {
            _documents.ClearEmbeddings();
            _embeddedWith = model;
        }
        if (_documents.HasEmbeddings(document.Id)) return;
        var conversationId = _conversationId;
        if (_features!.Attachments.LoadEmbeddings(conversationId, document.Id, model) is { } saved && _documents.SetEmbeddings(document.Id, saved)) return;
        var addon = Winference.Core.Media.MediaAddons.Find(model)!;
        var vectors = await _features.Media!.Service.EmbedAsync(model,
            document.Chunks.Select(chunk => addon.DocumentPrefix + chunk.Content).ToArray(), cancellationToken);
        if (conversationId != _conversationId || !_documents.SetEmbeddings(document.Id, vectors)) return;
        try { _features.Attachments.SaveEmbeddings(conversationId, document.Id, model, vectors); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private async Task<bool> FitsContextAsync(IReadOnlyList<ChatMessage> messages, CancellationToken cancellationToken)
    {
        var count = await _broker.CountPromptTokensAsync(messages, cancellationToken);
        return (long)count.Tokens + _profile.MaxOutputTokens <= _profile.ContextLength;
    }

    /// <summary>Runs one requested tool, asking first when it can see the user's files.</summary>
    private async Task<(string Note, string Message)> RunToolAsync(ToolCall call, ChatMessageViewModel turn, CancellationToken cancellationToken)
    {
        var tool = _features!.Tools.Find(call.Name)!;
        var label = BuiltInTools.ResolvePath(call.Arguments) is { } path ? $"{call.Name} on {path}" : call.Name;
        if (tool.AsksFirst)
        {
            turn.Status = "Waiting for your permission…";
            var allowed = await _features.ConfirmTool(call, tool);
            cancellationToken.ThrowIfCancellationRequested();
            if (!allowed)
                return ($"*You didn't allow {label}.*",
                    $"The user did not allow {call.Name} to run. Answer without it and say what you could not check.");
        }
        turn.Status = $"Using {call.Name}…";
        var result = await _features.Tools.ExecuteAsync(call, cancellationToken);
        return ($"*Used {label}.*",
            $"Result of {call.Name}:\n{result}\n\nUse this result to answer my earlier message. Don't request the same tool again with the same arguments.");
    }

}
