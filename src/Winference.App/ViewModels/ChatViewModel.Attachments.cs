using System.Collections.ObjectModel;
using Winference.Core.Rag;
using Winference.Core.Runtime;
using Winference.Infrastructure.Chat;

namespace Winference.App.ViewModels;

public sealed partial class ChatViewModel
{
    /// <summary>Documents attached to the open chat. Their text is offered to the model with each message.</summary>
    public ObservableCollection<AttachmentItem> Attachments { get; } = [];
    public bool HasAttachments => Attachments.Count > 0;
    private string _attachingDetail = string.Empty;
    /// <summary>Progress while a PDF or picture is read, such as "report.pdf: Reading page 3 of 12…".</summary>
    public string AttachingDetail
    {
        get => _attachingDetail;
        private set
        {
            if (_attachingDetail == value) return;
            _attachingDetail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsReadingDocument));
        }
    }
    public bool IsReadingDocument => _attachingDetail.Length > 0;
    public bool CanAttach => _features is not null && _allowLoad && !_attaching && !_generating && !_shuttingDown &&
        !_modeTransitioning && Attachments.Count < ConversationAttachmentStore.MaxAttachmentsPerChat;
    public bool CanRemoveAttachment => !_generating && !_shuttingDown;
    /// <summary>True when the loaded model can see pictures, so attached pictures are sent as images.</summary>
    public bool SupportsImages => _profile.SupportsImages && _features is not null;

    private string? _pendingImage;
    /// <summary>A picture waiting to go with the next message, relative to the images folder.</summary>
    public string? PendingImage
    {
        get => _pendingImage;
        private set
        {
            _pendingImage = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasPendingImage));
            OnPropertyChanged(nameof(PendingImageSource));
            OnPropertyChanged(nameof(CanSend));
            OnPropertyChanged(nameof(CanUseComposerAction));
            NotifyCommands();
        }
    }
    public bool HasPendingImage => _pendingImage is not null;
    public Microsoft.UI.Xaml.Media.ImageSource? PendingImageSource => _pendingImage is null || _features is null ? null
        : new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(System.IO.Path.Combine(_features.ImagesRoot, _pendingImage)));

    /// <summary>Shrinks a picture and holds it for the next message. Returns a message for the user if it failed.</summary>
    public async Task<string?> AttachImageAsync(string path)
    {
        if (!SupportsImages || _generating) return "This model can't see pictures.";
        try
        {
            var bytes = await Winference.App.Services.ImagePreparation.PrepareAsync(path);
            var relative = System.IO.Path.Combine(_conversationId.ToString("N"), "sent-" + Guid.NewGuid().ToString("N") + ".jpg");
            var full = System.IO.Path.Combine(_features!.ImagesRoot, relative);
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
            await System.IO.File.WriteAllBytesAsync(full, bytes);
            RemovePendingImage();
            PendingImage = relative;
            return null;
        }
        catch (RuntimeException error) { return error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "The picture couldn't be saved in Winference's data folder.";
        }
    }

    public void RemovePendingImage()
    {
        if (_pendingImage is null) return;
        try { System.IO.File.Delete(System.IO.Path.Combine(_features!.ImagesRoot, _pendingImage)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        PendingImage = null;
    }

    private byte[]? ReadImage(string? relative)
    {
        if (relative is null || _features is null) return null;
        try { return System.IO.File.ReadAllBytes(System.IO.Path.Combine(_features.ImagesRoot, relative)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The microphone shows once a speech add-on is installed.</summary>
    public bool HasSpeechInput => _features?.Media?.ActiveModel(Winference.Core.Media.MediaKind.SpeechInput) is not null;
    public bool HasImageAddon => _features?.Media?.ActiveModel(Winference.Core.Media.MediaKind.Image) is not null;
    public bool CanDictate => HasSpeechInput && !_shuttingDown && !IsDraftReadOnly;
    public bool CanStartImage => HasImageAddon && !_generating && !_shuttingDown;
    public const string ImageCommand = "/image ";

    private void Media_Changed(object? sender, EventArgs args)
    {
        OnPropertyChanged(nameof(HasSpeechInput));
        OnPropertyChanged(nameof(HasImageAddon));
        OnPropertyChanged(nameof(CanDictate));
        OnPropertyChanged(nameof(CanStartImage));
    }

    /// <summary>Turns a recording into text with the installed speech add-on. Returns the text, or throws a RuntimeException.</summary>
    public async Task<string> TranscribeAsync(byte[] wav, CancellationToken cancellationToken)
    {
        if (_features?.Media is not { } media || media.ActiveModel(Winference.Core.Media.MediaKind.SpeechInput) is not { } model)
            throw new RuntimeException("speech_unavailable", "Get a speech add-on in Settings first.");
        MarkActive();
        return await media.Service.TranscribeAsync(model, wav, cancellationToken);
    }
    private void ReloadAttachments()
    {
        RemovePendingImage();
        Attachments.Clear();
        _documents = _features is null || _conversationId == Guid.Empty ? new() : _features.Attachments.LoadIndex(_conversationId);
        _embeddedWith = null;
        if (_features is not null && _conversationId != Guid.Empty)
            foreach (var item in _features.Attachments.List(_conversationId)) Attachments.Add(AttachmentItem.From(item));
        OnAttachmentsChanged();
    }

    /// <summary>Reads a document and attaches it to the open chat. Returns a message for the user if it failed.</summary>
    public async Task<string?> AttachAsync(string path)
    {
        if (!CanAttach || _features is null) return "Documents can't be attached right now.";
        _attaching = true;
        OnAttachmentsChanged();
        var conversationId = _conversationId;
        try
        {
            var name = System.IO.Path.GetFileName(path);
            var progress = new Progress<string>(detail => AttachingDetail = $"{name}: {detail}");
            if (Winference.App.Services.WindowsDocumentReader.NeedsOcr(path)) AttachingDetail = $"{name}: starting…";
            var text = await Winference.App.Services.WindowsDocumentReader.ReadAsync(path, progress);
            if (conversationId != _conversationId) return null;
            var item = await Task.Run(() => _features.Attachments.Add(conversationId, System.IO.Path.GetFileName(path), text));
            if (conversationId != _conversationId) return null;
            var document = _documents.AddDocument(item.FileName, text, item.Id);
            Attachments.Add(AttachmentItem.From(item));
            // Index for search by meaning now, so the first question doesn't wait. Failure only means keyword search.
            if (_features.Media?.ActiveModel(Winference.Core.Media.MediaKind.Embeddings) is { } model)
            {
                AttachingDetail = $"{item.FileName}: preparing search…";
                try { await EmbedDocumentAsync(document, model, CancellationToken.None); }
                catch (RuntimeException error) { Winference.App.Diagnostics.AppDiagnostics.WriteException("documents.index.failed", error); }
            }
            return null;
        }
        catch (RuntimeException error) { return error.Message; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "The document could not be saved in Winference's data folder. Check its storage access and try again.";
        }
        finally
        {
            _attaching = false;
            AttachingDetail = string.Empty;
            OnAttachmentsChanged();
        }
    }

    public void RemoveAttachment(string id)
    {
        if (_features is null || !CanRemoveAttachment) return;
        try { _features.Attachments.Remove(_conversationId, id); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        _documents.RemoveDocument(id);
        if (Attachments.FirstOrDefault(item => item.Id == id) is { } existing) Attachments.Remove(existing);
        OnAttachmentsChanged();
    }

    private void OnAttachmentsChanged()
    {
        OnPropertyChanged(nameof(HasAttachments));
        OnPropertyChanged(nameof(CanAttach));
        OnPropertyChanged(nameof(CanRemoveAttachment));
    }

}
