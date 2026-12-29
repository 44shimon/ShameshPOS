using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels;

/// <summary>
/// Send Feedback (F3 menu): whoever is logged in says what kind of feedback it is, writes it, and gives the
/// phone number and e-mail address they can be answered at (both are required). The store, the register, the
/// user's name and the POS version go with it; nothing about sales, customers or cards does. The phone number
/// and e-mail address start as the ones the store registered with.
/// </summary>
public partial class FeedbackViewModel(IFeedbackService feedback, ILogger logger, StoreInfo? store = null) : ObservableObject, IKeyboardHandler
{
    public const string SentText = "Thank you. Your feedback was sent.";
    public const string KeptText =
        "Thank you. Your feedback is saved on this register.\nIt could not be sent just now, and will be sent by itself when the internet connection is back.";

    private readonly int _waiting = feedback.WaitingCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsProblem), nameof(IsIdea), nameof(IsOther), nameof(MessageLabel))]
    private FeedbackKind _kind = FeedbackKind.Problem;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend), nameof(CountText), nameof(IsTooLong), nameof(MissingText))]
    private string _message = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend), nameof(MissingText))]
    private string _phone = store?.Phone ?? "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend), nameof(MissingText))]
    private string _email = store?.Email ?? "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    public bool IsProblem => Kind == FeedbackKind.Problem;
    public bool IsIdea => Kind == FeedbackKind.Idea;
    public bool IsOther => Kind == FeedbackKind.Other;

    public string MessageLabel => Kind switch
    {
        FeedbackKind.Problem => "WHAT WENT WRONG, AND WHAT WERE YOU DOING?",
        FeedbackKind.Idea => "WHAT WOULD MAKE THE POS BETTER?",
        _ => "YOUR MESSAGE",
    };

    public int MaxMessageLength => FeedbackService.MaxMessageLength;
    public int MaxPhoneLength => FeedbackService.MaxPhoneLength;
    public int MaxEmailLength => FeedbackService.MaxEmailLength;

    /// <summary>Counted the way the service counts it (a line break is one character).</summary>
    private int Length => FeedbackService.TidyMessage(Message).Length;
    public bool IsTooLong => Length > MaxMessageLength;
    public string CountText => $"{Length:N0} of {MaxMessageLength:N0}";
    public bool CanSend => !IsBusy && Length > 0 && !IsTooLong && FeedbackService.IsPhone(Phone) && FeedbackService.IsEmail(Email);

    /// <summary>What still has to be filled in before the feedback can be sent, or null when nothing is missing.</summary>
    public string? MissingText
    {
        get
        {
            var missing = new List<string>();
            if (Length == 0) missing.Add("your message");
            switch (FeedbackService.CheckPhone(Phone))
            {
                case PhoneFault.Missing: missing.Add("your phone number"); break;
                case PhoneFault.Incomplete: missing.Add("a complete phone number, with the area code"); break;
                case PhoneFault.NotANumber: missing.Add("only the phone number, like 718-555-0100"); break;
                case PhoneFault.NotReal: missing.Add("a real phone number (outside the US, start with + and the country code)"); break;
            }
            if (!FeedbackService.IsEmail(Email))
                missing.Add(string.IsNullOrWhiteSpace(Email) ? "your e-mail address" : "an e-mail address like name@example.com");
            return missing.Count == 0 ? null : "Still needed: " + string.Join("; ", missing) + ".";
        }
    }

    public string SentWithText =>
        "Sent with your message: the store's name, this register's name, your name and the POS version. " +
        "Nothing about sales, customers or cards is sent.";

    /// <summary>Earlier feedback from this register that has not reached the sheet yet, or null when there is none.</summary>
    public string? WaitingText => _waiting switch
    {
        0 => null,
        1 => "One earlier feedback from this register is still waiting to be sent. It goes by itself when the internet connection is back.",
        _ => $"{_waiting} earlier feedback from this register are still waiting to be sent. They go by themselves when the internet connection is back.",
    };

    /// <summary>Raised when the screen closes: with what to tell the user after sending, or null when nothing was sent.</summary>
    public event EventHandler<string?>? Closed;

    [RelayCommand]
    private void SetKind(string kind)
    {
        if (!IsBusy && Enum.TryParse<FeedbackKind>(kind, out var chosen)) Kind = chosen;
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (!CanSend) return;
        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var sent = await feedback.SubmitAsync(Kind, Message, Phone, Email);
            Closed?.Invoke(this, sent ? SentText : KeptText);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Sending feedback failed unexpectedly");
            ErrorMessage = "Your feedback could not be sent. Please try again.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        if (!IsBusy) Closed?.Invoke(this, null);
    }

    public bool HandleKey(Key key, bool textInputFocused)
    {
        if (IsBusy) return true;
        switch (key)
        {
            case Key.Escape:
                Cancel();
                return true;
            case >= Key.F1 and <= Key.F24:
                return true;
        }
        // Typing (and Enter, which starts a new line in the message) belongs to the box that has the keyboard;
        // with no box focused nothing may reach the register underneath.
        return !textInputFocused;
    }
}
