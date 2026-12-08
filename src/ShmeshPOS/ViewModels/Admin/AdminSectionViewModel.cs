using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using ShmeshPOS.Infrastructure;
using ShmeshPOS.Services;

namespace ShmeshPOS.ViewModels.Admin;

/// <summary>What the administration screen needs from each tab.</summary>
public interface IAdminSection
{
    Task InitializeAsync();
    Task<bool> ConfirmDiscardAsync();
    ICommand SaveCommand { get; }

    /// <summary>The open import overlay, if any.</summary>
    ImportViewModel? Import { get; }

    /// <summary>The open "change the ticked records" overlay, if any.</summary>
    BulkEditViewModel? Bulk { get; }
}

/// <summary>A form for one record. Tracks unsaved changes so switching away can ask before discarding them.</summary>
public abstract partial class EditorViewModel : ObservableObject
{
    private bool _tracking;

    [ObservableProperty]
    private bool _isDirty;

    public abstract bool IsNew { get; }

    /// <summary>Call at the end of the derived constructor, after the fields are loaded.</summary>
    protected void StartTracking() => _tracking = true;

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (_tracking && e.PropertyName != nameof(IsDirty) && IsTracked(e.PropertyName))
            IsDirty = true;
    }

    /// <summary>Override to exclude display-only properties (e.g. loaded history) from unsaved-change tracking.</summary>
    protected virtual bool IsTracked(string? propertyName) => true;

    protected static decimal ParseDecimal(string text, string error)
    {
        var cleaned = text.Trim().Replace(CultureInfo.CurrentCulture.NumberFormat.CurrencySymbol, "").Replace("%", "");
        return decimal.TryParse(cleaned, NumberStyles.Number, CultureInfo.CurrentCulture, out var value)
            ? value
            : throw new PosException(error);
    }

    protected static int ParseInt(string text, string error) =>
        string.IsNullOrWhiteSpace(text) ? 0
        : int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var value) ? value
        : throw new PosException(error);
}

public partial class AdminRowViewModel<T>(T item) : ObservableObject
{
    public T Item { get; } = item;

    [ObservableProperty]
    private bool _isSelected;

    /// <summary>Ticked for a bulk change (independent of which row is open in the editor).</summary>
    [ObservableProperty]
    private bool _isChecked;
}

/// <summary>
/// List-plus-form screen shared by products, categories and users: filter the list, pick a row to edit it,
/// or start a new record; save goes through the matching admin service, which does all validation.
/// </summary>
public abstract partial class AdminSectionViewModel<TItem, TEditor>(IDialogService dialogs, ILogger logger) : ObservableObject, IAdminSection
    where TItem : class
    where TEditor : EditorViewModel
{
    private IReadOnlyList<TItem> _all = [];
    private int? _selectedId;
    private readonly HashSet<int> _checkedIds = [];

    public abstract string Title { get; }
    public abstract string NewLabel { get; }

    [ObservableProperty]
    private IReadOnlyList<AdminRowViewModel<TItem>> _rows = [];

    [ObservableProperty]
    private string _filterText = "";

    [ObservableProperty]
    private bool _showDisabled = true;

    [ObservableProperty]
    private TEditor? _editor;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private ImportViewModel? _import;

    [ObservableProperty]
    private BulkEditViewModel? _bulk;

    public int TotalCount => _all.Count;

    // ---- Ticking rows, changing them together, and saving the list to a spreadsheet ----

    /// <summary>Whether rows can be ticked and changed together.</summary>
    public virtual bool CanBulkEdit => false;

    /// <summary>Whether the list can be saved as a spreadsheet (CSV) that the import reads back.</summary>
    public virtual bool CanExport => false;

    public int CheckedCount => _checkedIds.Count;
    public bool HasChecked => _checkedIds.Count > 0;
    public string CheckedText => $"{CheckedCount} ticked";

    /// <summary>Builds the overlay that changes the given (ticked) records; only called when <see cref="CanBulkEdit"/> is true.</summary>
    protected virtual BulkEditViewModel? CreateBulkEdit(IReadOnlyList<TItem> items) => null;

    /// <summary>The suggested file name and CSV text for the given (shown) records; only called when <see cref="CanExport"/> is true.</summary>
    protected virtual (string FileName, string Csv)? CreateExport(IReadOnlyList<TItem> items) => null;

    /// <summary>For the Save dialog of <see cref="ExportCommand"/>; null for sections that cannot export.</summary>
    protected virtual IFileDialogService? Files => null;

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AdminRowViewModel<TItem>.IsChecked) || sender is not AdminRowViewModel<TItem> row) return;
        if (row.IsChecked) _checkedIds.Add(IdOf(row.Item));
        else _checkedIds.Remove(IdOf(row.Item));
        NotifyChecked();
    }

    private void NotifyChecked()
    {
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(HasChecked));
        OnPropertyChanged(nameof(CheckedText));
    }

    /// <summary>Ticks every row currently shown (after the filter).</summary>
    [RelayCommand]
    private void CheckAllShown()
    {
        foreach (var row in Rows) row.IsChecked = true;
    }

    [RelayCommand]
    private void ClearChecks()
    {
        _checkedIds.Clear();
        foreach (var row in Rows) row.IsChecked = false;
        NotifyChecked();
    }

    [RelayCommand]
    private async Task OpenBulkAsync()
    {
        if (IsBusy || Bulk is not null || Import is not null || !CanBulkEdit || !HasChecked) return;
        if (!await ConfirmDiscardAsync()) return;
        Revert();

        var items = _all.Where(i => _checkedIds.Contains(IdOf(i))).ToList();
        var bulk = CreateBulkEdit(items);
        if (bulk is null) return;
        bulk.Applied += async (_, result) =>
        {
            _checkedIds.Clear();
            await LoadAsync(_selectedId);
            var kept = result.Unchanged == 0 ? "" : $" {result.Unchanged} already had these values.";
            StatusMessage = $"Changed {result.Changed} of {result.Changed + result.Unchanged}.{kept} Backup saved first: {Path.GetFileName(result.Backup.Path)}.";
        };
        bulk.Closed += (_, _) => Bulk = null;
        ErrorMessage = null;
        StatusMessage = null;
        Bulk = bulk;
    }

    /// <summary>Saves the rows currently shown as a CSV file that Excel opens and the import reads back.</summary>
    [RelayCommand]
    private void Export()
    {
        if (IsBusy || !CanExport || Files is not { } files) return;
        var items = Rows.Select(r => r.Item).ToList();
        if (items.Count == 0)
        {
            ErrorMessage = "There is nothing in the list to export.";
            return;
        }
        if (CreateExport(items) is not { } export) return;

        var path = files.PickSaveFile($"Export {Title.ToLowerInvariant()}", export.FileName, "CSV file (*.csv)|*.csv");
        if (path is null) return;
        try
        {
            // UTF-8 with BOM so Excel shows accented names correctly when it opens the file.
            File.WriteAllText(path, export.Csv, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            ErrorMessage = null;
            StatusMessage = $"Exported {items.Count} to {path}. Edit it in Excel, save, then use Import… to bring the changes back.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(ex, "Exporting {Section} failed", Title);
            ErrorMessage = "Unable to save the file there. Close it in Excel if it is open, or try another folder.";
        }
    }

    /// <summary>Whether this list can be filled from a spreadsheet.</summary>
    public virtual bool CanImport => false;

    /// <summary>Builds the import overlay for this list; only called when <see cref="CanImport"/> is true.</summary>
    protected virtual ImportViewModel? CreateImport() => null;

    [RelayCommand]
    private async Task OpenImportAsync()
    {
        if (IsBusy || Import is not null || !CanImport) return;
        if (!await ConfirmDiscardAsync()) return;

        var import = CreateImport();
        if (import is null) return;
        import.Imported += async (_, _) => await LoadAsync(_selectedId);
        import.Closed += (_, _) => Import = null;
        Import = import;
    }

    protected IDialogService Dialogs => dialogs;
    protected ILogger Logger => logger;

    Task IAdminSection.InitializeAsync() => LoadAsync();
    ICommand IAdminSection.SaveCommand => SaveCommand;

    /// <summary>Called after a record (or a blank new record) is opened in the editor.</summary>
    protected virtual void OnOpened(TEditor editor, TItem? item)
    {
    }

    partial void OnFilterTextChanged(string value) => ApplyFilter();
    partial void OnShowDisabledChanged(bool value) => ApplyFilter();

    protected abstract Task<IReadOnlyList<TItem>> FetchAsync();
    protected abstract int IdOf(TItem item);
    protected abstract string NameOf(TItem item);
    protected abstract bool IsActive(TItem item);
    protected abstract bool Matches(TItem item, string filter);
    protected abstract TEditor CreateEditor(TItem? item);

    /// <returns>The id of the saved record.</returns>
    protected abstract Task<int> SaveEditorAsync(TEditor editor);

    public async Task LoadAsync(int? selectId = null)
    {
        IsBusy = true;
        try
        {
            _all = await FetchAsync();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load {Section}", Title);
            ErrorMessage = $"Unable to load {Title.ToLowerInvariant()}. Please try again.";
            return;
        }
        finally
        {
            IsBusy = false;
        }

        OnPropertyChanged(nameof(TotalCount));
        _checkedIds.IntersectWith(_all.Select(IdOf));
        NotifyChecked();
        var item = selectId is { } id ? _all.FirstOrDefault(i => IdOf(i) == id) : null;
        Open(item ?? _all.FirstOrDefault());
    }

    private void ApplyFilter()
    {
        var filter = FilterText.Trim();
        var rows = _all
            .Where(i => (ShowDisabled || IsActive(i)) && (filter.Length == 0 || Matches(i, filter)))
            .Select(i => new AdminRowViewModel<TItem>(i) { IsSelected = IdOf(i) == _selectedId, IsChecked = _checkedIds.Contains(IdOf(i)) })
            .ToList();
        // Ticks are remembered by id, so they survive filtering (rows are rebuilt each time).
        foreach (var row in rows) row.PropertyChanged += OnRowChanged;
        Rows = rows;
    }

    private void Open(TItem? item)
    {
        _selectedId = item is null ? null : IdOf(item);
        ApplyFilter();
        Editor = CreateEditor(item);
        ErrorMessage = null;
        OnOpened(Editor, item);
    }

    public async Task<bool> ConfirmDiscardAsync() =>
        Editor is not { IsDirty: true } ||
        await dialogs.ConfirmAsync("Unsaved Changes", "Discard the changes you made?", "Discard", "Keep Editing");

    [RelayCommand]
    private async Task SelectAsync(AdminRowViewModel<TItem>? row)
    {
        if (row is null || IsBusy || IdOf(row.Item) == _selectedId) return;
        if (!await ConfirmDiscardAsync()) return;
        StatusMessage = null;
        Open(row.Item);
    }

    [RelayCommand]
    private async Task NewAsync()
    {
        if (IsBusy || !await ConfirmDiscardAsync()) return;
        StatusMessage = null;
        Open(null);
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (Editor is null || IsBusy) return;

        IsBusy = true;
        ErrorMessage = null;
        StatusMessage = null;
        int savedId;
        try
        {
            savedId = await SaveEditorAsync(Editor);
        }
        catch (PosException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Saving in {Section} failed", Title);
            ErrorMessage = "Unable to save. Please try again.";
            return;
        }
        finally
        {
            IsBusy = false;
        }

        await LoadAsync(savedId);
        StatusMessage = _all.FirstOrDefault(i => IdOf(i) == savedId) is { } saved ? $"Saved “{NameOf(saved)}”." : "Saved.";
    }

    [RelayCommand]
    private void Revert()
    {
        if (IsBusy) return;
        Open(_selectedId is { } id ? _all.FirstOrDefault(i => IdOf(i) == id) : null);
        StatusMessage = null;
    }
}
