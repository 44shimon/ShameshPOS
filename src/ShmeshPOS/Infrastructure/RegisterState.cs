namespace ShmeshPOS.Infrastructure;

/// <summary>What the rest of the program may ask about the register screen, e.g. before a software update.</summary>
public interface IRegisterState
{
    /// <summary>True while the register has items in a sale that is not yet paid, held or cleared.</summary>
    bool SaleInProgress { get; }

    /// <summary>Called by the register screen each time a cashier signs in.</summary>
    void Track(Func<bool> saleInProgress);
}

public class RegisterState : IRegisterState
{
    private Func<bool>? _saleInProgress;

    public bool SaleInProgress => _saleInProgress?.Invoke() ?? false;

    public void Track(Func<bool> saleInProgress) => _saleInProgress = saleInProgress;
}
