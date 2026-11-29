using System;

namespace AiStudioProxy.Services;

public enum NoticeLevel
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record Notice(string Title, string Message, NoticeLevel Level, DateTimeOffset At);

/// <summary>
/// One-way notification bus so services and view models can surface messages
/// without a hard reference to the shell view.
/// </summary>
public sealed class NotificationService
{
    public event Action<Notice>? Raised;

    public void Show(string title, string message, NoticeLevel level = NoticeLevel.Info) =>
        Raised?.Invoke(new Notice(title, message, level, DateTimeOffset.Now));

    public void Success(string title, string message) => Show(title, message, NoticeLevel.Success);

    public void Warning(string title, string message) => Show(title, message, NoticeLevel.Warning);

    public void Error(string title, string message) => Show(title, message, NoticeLevel.Error);
}
