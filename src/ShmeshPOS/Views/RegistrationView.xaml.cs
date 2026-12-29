using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using ShmeshPOS.ViewModels;

namespace ShmeshPOS.Views;

public partial class RegistrationView : UserControl
{
    public RegistrationView()
    {
        InitializeComponent();
        // Typing starts in the first box that is still empty (the store's name may already be there from setup).
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input,
            () => Keyboard.Focus(string.IsNullOrWhiteSpace(NameInput.Text) ? NameInput : AddressInput));
        PreviewKeyDown += OnPreviewKeyDown;
    }

    /// <summary>
    /// Enter starts a new line in the address. In the one-line boxes it moves on to the next box and never
    /// registers: a barcode scanned by mistake ends with Enter, and that must not send a half-filled form.
    /// Registering from the keyboard is Ctrl+Enter.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not RegistrationViewModel registration) return;

        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            if (registration.RegisterCommand.CanExecute(null)) registration.RegisterCommand.Execute(null);
        }
        else if (Keyboard.FocusedElement is TextBox box && !ReferenceEquals(box, AddressInput))
        {
            e.Handled = true;
            box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }
    }
}
