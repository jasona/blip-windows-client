using Blip.Windows.Services;
using Blip.Core.Logic;
using Blip.Core.Protocol;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Blip.Windows.ViewModels;

public enum BubbleKind { Theirs, MineBlue, MineGreen }

/// <summary>One bubble. Built from a bridge message, or optimistic while a send is in flight.</summary>
public sealed partial class MessageViewModel : ObservableObject
{
    public Message Model { get; private set; }
    public string Key { get; }

    [ObservableProperty] private bool _pending;
    [ObservableProperty] private string _failure = "";
    [ObservableProperty] private string _receipt = "";
    [ObservableProperty] private string _reactionStatus = "";
    [ObservableProperty] private string _sendStatus = "";
    [ObservableProperty] private bool _showSender;
    [ObservableProperty] private string _dayHeader = "";
    /// <summary>First and last bubble of a run from one sender: spacing, sender name, tail and avatar.</summary>
    [ObservableProperty] private bool _groupStart = true;
    [ObservableProperty] private bool _groupEnd = true;

    public IReadOnlyList<AttachmentViewModel> Attachments { get; }
    public bool HasAttachments => Attachments.Count > 0;
    public bool HasSendStatus => SendStatus.Length > 0;
    internal long PendingAfterId { get; init; }
    internal string? PendingAttachmentName { get; init; }
    internal bool SendStarted { get; set; }

    /// <summary>The window's view model: the bubble's context menu runs its commands.</summary>
    public MainViewModel? Owner { get; init; }

    public MessageViewModel(Message m, BlipSession session, bool isGroup, string? pendingKey = null,
        IReadOnlyList<AttachmentViewModel>? attachments = null)
    {
        Model = m;
        Key = pendingKey ?? (m.Guid is { Length: > 0 } g ? g : m.Id.ToString());
        IsGroup = isGroup;
        Attachments = attachments ?? (m.Attachments ?? [])
            .Where(a => a.Id is not null)
            .Select(a => new AttachmentViewModel(a, session))
            .ToList();
        if (m.Failed) Failure = $"Not delivered (error {m.Error})";
    }

    public bool IsGroup { get; }
    public bool IsMine => Model.FromMe;
    public BubbleKind Kind => !IsMine ? BubbleKind.Theirs
        : SendServiceSelector.IsGreen(Model.Service) ? BubbleKind.MineGreen : BubbleKind.MineBlue;
    public bool IsTheirs => Kind == BubbleKind.Theirs;
    public bool IsBlue => Kind == BubbleKind.MineBlue;
    public bool IsGreenBubble => Kind == BubbleKind.MineGreen;
    private bool CanReact => Owner is { IsReadOnlyFolder: false } && !string.IsNullOrEmpty(Model.Guid)
        && !IsRetracted && !Pending && !HasFailure && Model.Scheduled != true;
    public bool TapbacksEnabled => CanReact && Owner?.TapbacksEnabled == true;
    public bool ShowTapbackSettings => CanReact && !TapbacksEnabled;
    public bool RepliesEnabled => Owner?.RepliesEnabled == true && !string.IsNullOrEmpty(Model.Guid) && !IsRetracted;

    [RelayCommand] private void Copy() => Owner?.CopyTextCommand.Execute(this);
    [RelayCommand] private Task Reply() => Owner?.ReplyToCommand.ExecuteAsync(this) ?? Task.CompletedTask;
    [RelayCommand] private Task React(string kind) => Owner?.ReactToAsync(this, kind) ?? Task.CompletedTask;

    /// <summary>Only web links: a message can carry any URI scheme.</summary>
    [RelayCommand]
    private void OpenLink()
    {
        if (Uri.TryCreate(LinkUrl, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
    }

    /// <summary>Text minus the object-replacement chars Messages leaves where attachments sat.</summary>
    public string Text => Model.Retracted == true ? "" : Model.Text.Replace("￼", "").Trim();
    public bool HasText => Text.Length > 0;
    public bool IsRetracted => Model.Retracted == true;
    public string Sender => Model.Name ?? (Model.Handle is { } h ? ChatIds.Pretty(h) : "");
    public string Time => Formatting.BubbleTime(Model.Time);
    public string Meta
    {
        get
        {
            var parts = new List<string> { Time };
            if (Model.Edited == true) parts.Add("Edited");
            if (!string.IsNullOrEmpty(Model.Effect)) parts.Add("sent with " + Model.Effect);
            if (Model.Scheduled == true) parts.Add("Send Later");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Edited, effect, Send Later: what a bubble says beyond its time (the time is a tooltip).</summary>
    public string Extra => string.Join(" · ", Meta.Split(" · ").Skip(1));
    public bool HasExtra => Extra.Length > 0;
    public string TimeTip => Model.Time.ToLocalTime().ToString("f", System.Globalization.CultureInfo.CurrentCulture);

    public bool HasBubble => HasText || HasReply || IsRetracted || HasLink;
    public bool ShowTail => GroupEnd && HasBubble;
    public bool HasGroupGutter => IsGroup && !IsMine;
    public bool ShowGroupAvatar => HasGroupGutter && GroupEnd;
    public string SenderInitials => Formatting.Initials(Sender);
    public bool SenderHasInitials => SenderInitials != "#";
    public Avalonia.Media.IBrush SenderBrush => Formatting.AvatarBrush(Model.Handle ?? Sender);

    partial void OnGroupEndChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowTail));
        OnPropertyChanged(nameof(ShowGroupAvatar));
    }

    public string Tapbacks => Model.Tapbacks is { Count: > 0 } t
        ? string.Join(" ", t.GroupBy(x => x.Emoji).Select(g => g.Count() > 1 ? $"{g.Key}{g.Count()}" : g.Key))
        : "";
    public bool HasTapbacks => Tapbacks.Length > 0;
    public bool HasAttachmentTapbacks => HasTapbacks && HasAttachments && !HasBubble;

    internal void SetOwnReaction(string? glyph)
    {
        var tapbacks = Model.Tapbacks?.Where(t => !t.FromMe).ToList() ?? [];
        if (glyph is not null) tapbacks.Add(new Tapback { FromMe = true, Emoji = glyph });
        Model = Model with { Tapbacks = tapbacks };
        OnPropertyChanged(nameof(Tapbacks));
        OnPropertyChanged(nameof(HasTapbacks));
        OnPropertyChanged(nameof(HasAttachmentTapbacks));
    }

    public string ReplyQuote => Model.ReplyTo is { } r
        ? (r.FromMe ? "You: " : "") + (r.Text.Length > 0 ? r.Text.Replace("￼", "").Trim() : r.Attachment?.Name ?? "attachment")
        : "";
    public bool HasReply => ReplyQuote.Length > 0;

    public string LinkTitle => Model.Link is { } l ? (l.Title.Length > 0 ? l.Title : l.Url) : "";
    public string LinkUrl => Model.Link?.Url ?? "";
    public bool HasLink => Model.Link is not null;

    public bool HasFailure => Failure.Length > 0;
    public bool HasReceipt => Receipt.Length > 0;

    partial void OnPendingChanged(bool value)
    {
        foreach (var a in Attachments) a.IsPending = value;
    }

    partial void OnFailureChanged(string value) => OnPropertyChanged(nameof(HasFailure));
    partial void OnReceiptChanged(string value) => OnPropertyChanged(nameof(HasReceipt));
    partial void OnSendStatusChanged(string value) => OnPropertyChanged(nameof(HasSendStatus));

    /// <summary>Same content as a fresh load? Then keep this instance (and its loaded images).</summary>
    public bool SameAs(Message m) =>
        (Model with { Tapbacks = m.Tapbacks, Attachments = m.Attachments }) == m
        && (Model.Tapbacks ?? []).SequenceEqual(m.Tapbacks ?? [])
        && (Model.Attachments ?? []).SequenceEqual(m.Attachments ?? []);
}
