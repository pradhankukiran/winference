using Winference.Core.Rag;
using Winference.Core.Runtime;
using Winference.Core.Tools;
using Winference.Infrastructure.Chat;

namespace Winference.App.ViewModels;

public enum AppReadiness { Ready, Wait, Unavailable }

/// <summary>Services the chat uses beyond the model itself.</summary>
public sealed record ChatFeatures(
    ConversationAttachmentStore Attachments,
    ToolExecutionBroker Tools,
    Func<bool> ToolsEnabled,
    Func<ToolCall, LocalTool, Task<bool>> ConfirmTool,
    Winference.App.Services.MediaSelection? Media = null,
    string ImagesRoot = "",
    Func<string>? CustomInstructions = null,
    Func<double>? ResponseTemperature = null,
    Action<string, double>? RecordSpeed = null,
    ReplyMeter? Meter = null)
{
    public string Instructions() => CustomInstructions?.Invoke() ?? string.Empty;
    public double Temperature() => ResponseTemperature?.Invoke() ?? ResponseStyles.DefaultTemperature;
}

public sealed record AttachmentItem(string Id, string FileName, string SizeLabel)
{
    public string RemoveLabel => "Remove " + FileName;

    public static AttachmentItem From(AttachmentInfo info) => new(info.Id, info.FileName, info.SizeBytes switch
    {
        < 1024 => $"{info.SizeBytes} B",
        < 1024 * 1024 => $"{info.SizeBytes / 1024.0:0.#} KB",
        _ => $"{info.SizeBytes / (1024.0 * 1024):0.#} MB"
    });
}
