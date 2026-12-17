using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ShmeshPOS.ViewModels;

namespace ShmeshPOS.Views;

public partial class FeedbackView : UserControl
{
    public FeedbackView()
    {
        InitializeComponent();
        // The message takes typing straight away.
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Keyboard.Focus(MessageInput));
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>
    /// Enter starts a new line in the message, so sending from the keyboard is Ctrl+Enter. In the one-line boxes
    /// for the phone number and the e-mail address, Enter does nothing: a barcode scanned by mistake ends with
    /// Enter, and that must not send half-written feedback.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not FeedbackViewModel feedback) return;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (feedback.SendCommand.CanExecute(null)) feedback.SendCommand.Execute(null);
        }
        else if (ReferenceEquals(Keyboard.FocusedElement, PhoneInput) || ReferenceEquals(Keyboard.FocusedElement, EmailInput))
        {
            e.Handled = true;
        }
    }
}
