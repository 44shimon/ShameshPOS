using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Data;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Models;
using ShmeshPOS.Services;
using ShmeshPOS.ViewModels.Admin;

namespace ShmeshPOS.ViewModels;

/// <summary>Owns the top-level screen (start-up → login → POS) and routes keyboard input.</summary>
public partial class MainWindowViewModel(
    IServiceProvider services,
    DialogService dialogs,
    IDatabaseInitializer databaseInitializer,
    IProductService products,
    IApplicationControl app,
    IStoreRegistrationService registration,
    Microsoft.Extensions.Options.IOptions<PosOptions> options,
    ILogger<MainWindowViewModel> logger) : ObservableObject, IKeyboardHandler
{
    [ObservableProperty]
    private object? _currentView;

    /// <summary>The window's title: the store's name, as registered.</summary>
    [ObservableProperty]
    private string _title = options.Value.StoreName;

    public DialogService Dialogs { get; } = dialogs;

    public async Task StartAsync()
    {
        registration.Changed += (_, _) => Title = options.Value.StoreName;
        var startup = new StartupViewModel(app);
        startup.RetryRequested += async (_, _) => await InitializeAsync(startup);
        CurrentView = startup;
        await InitializeAsync(startup);
    }

    private async Task InitializeAsync(StartupViewModel startup)
    {
        try
        {
            startup.Status = "Connecting to database…";
            await databaseInitializer.InitializeAsync();
            if (await NeedsRegistrationAsync())
                ShowRegistration();
            else
                ShowLogin();
        }
        catch (PosException ex)
        {
            logger.LogError(ex, "Start-up failed");
            startup.ErrorMessage = ex.Message;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not connect to or initialise the database");
            startup.ErrorMessage = "Unable to connect to the Shmesh POS database.\nCheck that the server is running and the network is connected, then press Retry.";
        }
    }

    /// <summary>
    /// Reads the store's details (every screen shows the registered name from here on) and says whether this
    /// computer still has to ask for them. Whatever goes wrong here, the POS opens: registering never stands
    /// in the way of selling.
    /// </summary>
    private async Task<bool> NeedsRegistrationAsync()
    {
        try
        {
            // One reading of the details serves both: showing the store's name and knowing whether to ask.
            return await registration.NeedsRegistrationAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The store's details could not be read; the POS opens without them");
            return false;
        }
    }

    /// <summary>The store's server, the first time: ask whose store this is before anyone logs in.</summary>
    private void ShowRegistration()
    {
        var form = new RegistrationViewModel(registration, app, logger);
        form.Completed += async (_, message) =>
        {
            await Dialogs.ShowMessageAsync("Store Registered", message);
            ShowLogin();
        };
        CurrentView = form;
    }

    /// <summary>The store's details may have been changed on another register since this one last looked.</summary>
    private async Task RefreshStoreAsync()
    {
        try
        {
            await registration.RefreshAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The store's details could not be read again; the ones from before are kept");
        }
    }

    private void ShowLogin()
    {
        (CurrentView as IDisposable)?.Dispose();
        var login = services.GetRequiredService<LoginViewModel>();
        login.LoggedIn += async (_, user) => await ShowPosAsync(login, user);
        CurrentView = login;
        _ = login.InitializeAsync();
    }

    private async Task ShowPosAsync(LoginViewModel login, User user)
    {
        try
        {
            // Reload the catalog on every login so price and product changes are picked up.
            login.IsBusy = true;
            await RefreshStoreAsync();
            await products.LoadAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load product catalog");
            services.GetRequiredService<IAuthenticationService>().Logout();
            login.ErrorMessage = "Unable to load products. Please try again.";
            return;
        }
        finally
        {
            login.IsBusy = false;
        }

        var pos = services.GetRequiredService<PosViewModel>();
        pos.LogoutRequested += (_, _) => ShowLogin();
        pos.AdministrationRequested += async (_, _) => await ShowAdministrationAsync(pos);
        pos.ReportsRequested += async (_, _) => await ShowReportsAsync(pos);
        CurrentView = pos;
        await pos.CheckShiftAsync();
        await pos.CheckCardPaymentsAsync();
    }

    /// <summary>Opens the back office over the register. The POS view model (and its cart) is kept and restored on return.</summary>
    private async Task ShowAdministrationAsync(PosViewModel pos)
    {
        var admin = services.GetRequiredService<AdministrationViewModel>();
        admin.Closed += async (_, _) =>
        {
            try
            {
                // Pick up product, price and category changes straight away.
                await products.LoadAsync();
                pos.ReloadCatalog();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to reload catalog after administration");
                await Dialogs.ShowMessageAsync("Products Not Refreshed", "Changes were saved, but the register could not reload products.\nLog out and back in to see them.");
            }
            // The store's name may have been changed in Settings.
            pos.RefreshStoreName();
            CurrentView = pos;
        };
        CurrentView = admin;
        await admin.InitializeAsync();
    }

    /// <summary>Opens reports over the register; the sale in progress is kept.</summary>
    private async Task ShowReportsAsync(PosViewModel pos)
    {
        var reports = services.GetRequiredService<ReportsViewModel>();
        reports.Closed += (_, _) => CurrentView = pos;
        CurrentView = reports;
        await reports.InitializeAsync();
    }

    public bool HandleKey(Key key, bool textInputFocused) =>
        Dialogs.HandleKey(key, textInputFocused)
        || (CurrentView is IKeyboardHandler handler && handler.HandleKey(key, textInputFocused));
}
