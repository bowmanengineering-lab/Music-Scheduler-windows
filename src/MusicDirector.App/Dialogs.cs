using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace MusicDirector.App;

/// <summary>Confirm / alert / prompt dialogs and the native file and folder pickers (the web
/// app's PathPickerModal is replaced by the OS pickers plus a typed path box).</summary>
public static class Dialogs
{
    private static Window? Owner => (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;

    public static async Task<bool> ConfirmAsync(string message, string title = "Confirm", string okText = "OK", string cancelText = "Cancel")
    {
        var owner = Owner;
        if (owner is null) return false;
        var result = false;
        var dlg = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var ok = new Button { Content = okText, Classes = { "primary" }, MinWidth = 80 };
        var cancel = new Button { Content = cancelText, MinWidth = 80 };
        ok.Click += (_, _) => { result = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 16,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, ok } },
            },
        };
        await dlg.ShowDialog(owner);
        return result;
    }

    /// <summary>Confirm with an extra checkbox (for example "also delete the files"). Returns
    /// (confirmed, option ticked). The option starts unticked.</summary>
    public static async Task<(bool Ok, bool Option)> ConfirmWithOptionAsync(string message, string optionText, string title = "Confirm", string okText = "OK", string cancelText = "Cancel")
    {
        var owner = Owner;
        if (owner is null) return (false, false);
        var result = false;
        var dlg = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var option = new CheckBox { Content = optionText, IsChecked = false };
        var ok = new Button { Content = okText, Classes = { "primary" }, MinWidth = 80 };
        var cancel = new Button { Content = cancelText, MinWidth = 80 };
        ok.Click += (_, _) => { result = true; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 14,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                option,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, ok } },
            },
        };
        await dlg.ShowDialog(owner);
        return (result, result && option.IsChecked == true);
    }

    public static async Task AlertAsync(string message, string title = "Music Director")
    {
        var owner = Owner;
        if (owner is null) return;
        var dlg = new Window
        {
            Title = title, Width = 460, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var ok = new Button { Content = "OK", Classes = { "primary" }, MinWidth = 80, HorizontalAlignment = HorizontalAlignment.Right };
        ok.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 16,
            Children = { new ScrollViewer { MaxHeight = 400, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 } }, ok },
        };
        await dlg.ShowDialog(owner);
    }

    public static async Task<string?> PromptAsync(string message, string title = "Music Director", string initial = "")
    {
        var owner = Owner;
        if (owner is null) return null;
        string? result = null;
        var dlg = new Window
        {
            Title = title, Width = 420, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
        };
        var box = new TextBox { Text = initial };
        var ok = new Button { Content = "OK", Classes = { "primary" }, MinWidth = 80, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 80, IsCancel = true };
        ok.Click += (_, _) => { result = box.Text ?? ""; dlg.Close(); };
        cancel.Click += (_, _) => dlg.Close();
        dlg.Content = new StackPanel
        {
            Margin = new Thickness(20), Spacing = 12,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 }, box,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Children = { cancel, ok } },
            },
        };
        dlg.Opened += (_, _) => box.Focus();
        await dlg.ShowDialog(owner);
        return result;
    }

    public static async Task<string?> PickFolderAsync(string title, string? initial = null)
    {
        var owner = Owner;
        if (owner is null) return null;
        IStorageFolder? start = null;
        if (!string.IsNullOrWhiteSpace(initial))
        {
            try { if (Directory.Exists(initial)) start = await owner.StorageProvider.TryGetFolderFromPathAsync(initial); } catch { }
        }
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false, SuggestedStartLocation = start });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }

    public static async Task<string?> PickFileAsync(string title, IReadOnlyList<FilePickerFileType>? types = null, string? initial = null)
    {
        var owner = Owner;
        if (owner is null) return null;
        IStorageFolder? start = null;
        if (!string.IsNullOrWhiteSpace(initial))
        {
            try
            {
                var dir = Directory.Exists(initial) ? initial : Path.GetDirectoryName(initial);
                if (dir is not null && Directory.Exists(dir)) start = await owner.StorageProvider.TryGetFolderFromPathAsync(dir);
            }
            catch { }
        }
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false, FileTypeFilter = types, SuggestedStartLocation = start });
        return files.Count > 0 ? files[0].TryGetLocalPath() : null;
    }

    public static async Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<FilePickerFileType>? types = null, string? initial = null)
    {
        var owner = Owner;
        if (owner is null) return Array.Empty<string>();
        IStorageFolder? start = null;
        if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
        {
            try { start = await owner.StorageProvider.TryGetFolderFromPathAsync(initial); } catch { }
        }
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = true, FileTypeFilter = types, SuggestedStartLocation = start });
        return files.Select(f => f.TryGetLocalPath()).Where(p => p is not null).Select(p => p!).ToList();
    }

    public static async Task<string?> SaveFileAsync(string title, string suggestedName, IReadOnlyList<FilePickerFileType>? types = null)
    {
        var owner = Owner;
        if (owner is null) return null;
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = title, SuggestedFileName = suggestedName, FileTypeChoices = types });
        return file?.TryGetLocalPath();
    }

    public static readonly FilePickerFileType WavType = new("WAV audio") { Patterns = new[] { "*.wav", "*.WAV" } };
    public static readonly FilePickerFileType ImportAudioType = new("WAV and MP3 audio") { Patterns = new[] { "*.wav", "*.WAV", "*.mp3", "*.MP3" } };
    public static readonly FilePickerFileType AudioType = new("Audio files") { Patterns = new[] { "*.wav", "*.mp3", "*.mp2", "*.flac", "*.aac", "*.m4a", "*.ogg" } };
    public static readonly FilePickerFileType ExeType = new("Programs") { Patterns = new[] { "*.exe" } };
    public static readonly FilePickerFileType TextType = new("Text") { Patterns = new[] { "*.txt" } };
    public static readonly FilePickerFileType CsvType = new("CSV") { Patterns = new[] { "*.csv" } };
    public static readonly FilePickerFileType DbType = new("SQLite database") { Patterns = new[] { "*.db", "*.sqlite", "*.sqlite3" } };
}
