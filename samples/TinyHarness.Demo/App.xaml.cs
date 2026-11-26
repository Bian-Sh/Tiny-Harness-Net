using System.IO;
using System.Windows;
using TinyHarness.Wpf;
using TinyHarness.Wpf.Localization;

namespace TinyHarness.Demo;

public partial class App : Application
{
    private FileStream? dataLock;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var background = e.Args.Contains("--background", StringComparer.Ordinal);
        string? sandbox = null;
        try
        {
            var dataArgument = DirectoryArgument(e.Args, "--data");
            var source = DirectoryArgument(e.Args, "--settings-source");
            var importOnly = e.Args.Contains("--import-settings-only", StringComparer.Ordinal);
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var dataDirectory = dataArgument ?? Path.Combine(local, "TinyHarness", "Demo");
            var inSandbox = dataArgument is not null;
            if (!inSandbox && source is not null) throw new ArgumentException("--settings-source 必须使用独立的 --data 目录。");
            if (importOnly && source is null) throw new ArgumentException("--import-settings-only 需要指定 --settings-source。");
            DemoConfiguration.VerifyOrdinaryPath(dataDirectory);
            Directory.CreateDirectory(dataDirectory);
            if (inSandbox) sandbox = dataDirectory;
            DemoConfiguration.VerifyOrdinaryPath(Path.Combine(dataDirectory, ".demo.lock"));
            dataLock = new FileStream(Path.Combine(dataDirectory, ".demo.lock"), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
            foreach (var name in new[] { DemoConfiguration.ModelsFile, DemoConfiguration.ThemeFile, DemoConfiguration.LanguageFile })
                DemoConfiguration.VerifyOrdinaryPath(Path.Combine(dataDirectory, name));
            var configuration = DemoConfiguration.Open(dataDirectory);
            string? migrationError = null;
            string? migrationNotice = null;
            if (source is not null)
            {
                try
                {
                    if (!Directory.Exists(source)) throw new DirectoryNotFoundException();
                    var imported = DemoConfiguration.ImportFirstRun(dataDirectory, source, configuration);
                    if (imported?.Warnings.Count > 0) migrationNotice = string.Join("\n", imported.Warnings);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                { migrationError = "未能完整导入指定设置。现有目标设置未被覆盖。"; }
            }
            UiText.Initialize(Path.Combine(dataDirectory, DemoConfiguration.LanguageFile));
            ThemeService.Current.Initialize(Path.Combine(dataDirectory, DemoConfiguration.ThemeFile));
            if (importOnly) { Shutdown(migrationError is null && configuration.LoadError is null ? 0 : 2); return; }
            if (inSandbox && (e.Args.Contains("--dark") || e.Args.Contains("--glass")))
            {
                var preview = e.Args.Contains("--dark") ? ThemeOptions.Dark : ThemeOptions.Light;
                ThemeService.Current.Apply(preview with { GlassEnabled = e.Args.Contains("--glass"), Opacity = .35,
                    KeepGlassWhenInactive = e.Args.Contains("--keep-inactive") }, persist: false);
            }
            var window = new MainWindow(dataDirectory, configuration, inSandbox, background) { ShowActivated = !background };
            MainWindow = window;
            if (inSandbox)
            {
                var section = e.Args.Contains("--preview-ai") ? "AiModelSectionControl" : e.Args.Contains("--preview-wechat") ? "WechatSectionControl" :
                    e.Args.Contains("--preview-theme") ? "ThemeSectionControl" : null;
                if (section is not null) window.ContentRendered += OpenPreview;
                void OpenPreview(object? sender, EventArgs args) { window.ContentRendered -= OpenPreview; window.OpenSettings(section); }
            }
            if ((migrationError ?? migrationNotice) is { } status && !background)
                window.Loaded += (_, _) => window.ShowMigrationStatus(status, migrationError is not null);
            window.Show();
        }
        catch (Exception error)
        {
            dataLock?.Dispose();
            if (sandbox is not null)
            {
                try { File.WriteAllText(Path.Combine(sandbox, "startup-error.txt"), error.GetType().Name + ": " + error.Message); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (!background) MessageBox.Show("无法打开样例数据目录。请确认权限或使用 --data 指定一个新的目录。", "Tiny Harness", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static string? DirectoryArgument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index < 0) return null;
        if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal)) throw new ArgumentException(name + " 缺少目录。");
        return Path.GetFullPath(args[index + 1]);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        dataLock?.Dispose();
        base.OnExit(e);
    }
}
