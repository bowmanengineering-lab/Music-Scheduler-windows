using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Threading;
using MusicDirector.Core.Scanner;

namespace MusicDirector.App;

/// <summary>
/// Checked before any intro detection starts, so a missing piece is found out at once and not after watching a run that does nothing:
/// the Whisper program files that ship with the app, and the speech model (which is offered for download when it is missing or incomplete).
/// </summary>
public static class IntroPreflight
{
    private static IReadOnlyDictionary<string, long> ExpectedBytes => IntroDetector.ExpectedModelBytes;

    /// <summary>What is wrong with the Whisper program files, or null when they are in place.</summary>
    public static string? RuntimeProblem()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return null;
        var rid = RuntimeInformation.ProcessArchitecture switch { Architecture.X64 => "win-x64", Architecture.X86 => "win-x86", Architecture.Arm64 => "win-arm64", _ => null };
        if (rid is null) return null;
        var dir = AppContext.BaseDirectory;
        // a CPU without AVX (an old one, or some virtual machines) needs the "no AVX" build of Whisper
        if (RuntimeInformation.ProcessArchitecture == Architecture.X64 && !System.Runtime.Intrinsics.X86.Avx.IsSupported)
            return File.Exists(Path.Combine(dir, "runtimes", "noavx", "win-x64", "whisper.dll")) ? null
                : "This computer's processor has no AVX support, and the \"no AVX\" Whisper files (runtimes\noavx\win-x64\whisper.dll) are missing from the Music Director folder. Reinstall Music Director to restore them.";
        if (File.Exists(Path.Combine(dir, "runtimes", rid, "whisper.dll")) || File.Exists(Path.Combine(dir, "whisper.dll"))) return null;
        return $"The Whisper program files (runtimes\\{rid}\\whisper.dll) are missing from the Music Director folder, so intro detection cannot run. Reinstall Music Director to restore them.";
    }

    public static string? ModelProblem(IntroDetector detector, string model) => detector.ModelProblem(model);

    /// <summary>True when intro detection can start. Otherwise the user has been told why; a missing or incomplete model can be downloaded on the spot.</summary>
    public static async Task<bool> EnsureReadyAsync(AppState state, string modelChoice)
    {
        var model = (modelChoice ?? "base").Split(' ')[0].Trim().ToLowerInvariant();
        if (!ExpectedBytes.ContainsKey(model)) model = "base";
        var runtime = RuntimeProblem();
        if (runtime is not null) { await Dialogs.AlertAsync(runtime, "Whisper is not installed correctly"); return false; }
        var problem = ModelProblem(state.Intros, model);
        if (problem is null) return true;

        var mb = ExpectedBytes[model] / 1_000_000;
        var ask = $"The Whisper \"{model}\" speech model is {problem}. Intro detection cannot run without it.\n\nIt is a download of about {mb} MB. Download it now?";
        if (!await Dialogs.ConfirmAsync(ask, "Whisper speech model needed", "Download", "Cancel")) return false;

        var path = state.Intros.ModelPath(model);
        try { if (problem == "incomplete" && File.Exists(path)) File.Delete(path); }
        catch (Exception e) { await Dialogs.AlertAsync($"The incomplete model file could not be replaced ({e.Message}). Close anything using it and try again.", "Whisper speech model"); return false; }

        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var status = new TextBlock { Text = "Starting the download…", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var bar = new ProgressBar { Minimum = 0, Maximum = ExpectedBytes[model], IsIndeterminate = false, Height = 10 };
        var win = new Window
        {
            Title = "Downloading the Whisper speech model", Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Content = new StackPanel { Margin = new Thickness(20), Spacing = 12, Children = { new TextBlock { Text = $"Whisper \"{model}\" model, about {mb} MB", FontWeight = Avalonia.Media.FontWeight.SemiBold }, bar, status } },
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            try
            {
                var part = path + ".part";
                var have = File.Exists(part) ? new FileInfo(part).Length : 0;
                bar.Value = have; status.Text = $"{have / 1_000_000} of {mb} MB";
            }
            catch { }
        };
        Task? shown = owner is null ? null : win.ShowDialog(owner);
        timer.Start();
        string? failure = null;
        try { await state.Intros.EnsureModelAsync(model); }
        catch (Exception e) { failure = e.Message; }
        timer.Stop(); win.Close(); if (shown is not null) await shown;

        if (failure is not null)
        {
            await Dialogs.AlertAsync($"The Whisper model could not be downloaded: {failure}\n\nCheck the internet connection (the file comes from huggingface.co) and try again.", "Whisper speech model");
            return false;
        }
        if (ModelProblem(state.Intros, model) is not null)
        {
            await Dialogs.AlertAsync("The download finished but the model file is still not complete. Try again.", "Whisper speech model");
            return false;
        }
        return true;
    }
}
