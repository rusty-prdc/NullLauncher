using System.IO;
using System.Windows;

namespace NullLauncher.Core;

/// <summary>
/// Контейнер сервисов. Один экземпляр на процесс, создаётся при старте.
/// Каждый сервис сам подключает свои IPC-методы через RegisterIpc — модуль добавляется в одном месте.
/// </summary>
public sealed class AppServices
{
    public static AppServices? Current { get; private set; }

    public AppPaths Paths { get; }
    public SettingsService Settings { get; }
    public Database.DatabaseService Db { get; }
    public IpcRouter Router { get; } = new();
    public Instances.InstanceService Instances { get; }
    public Groups.GroupService Groups { get; }
    public Java.JavaService Java { get; }
    public Versions.VersionService Versions { get; }
    public Downloads.DownloadService Downloads { get; }
    public Minecraft.FileProvisioner Provisioner { get; }
    public Minecraft.LaunchService Launch { get; }
    public Accounts.AccountService Accounts { get; }
    public Skins.SkinService Skins { get; }
    public DiscordPresenceService Discord { get; }
    public NullLauncher.Media.MediaService Media { get; }
    public NullLauncher.Auth.AuthService Auth { get; }

    public event Action<string, object?>? Notify;

    public AppServices()
    {
        Current = this;
        Paths = new AppPaths();
        Settings = new SettingsService(Paths);

        // Пользовательская папка данных применяется до того, как сервисы начнут работать с файлами
        var dataDir = Settings.Get("dataDir", "");
        if (!string.IsNullOrWhiteSpace(dataDir) && Directory.Exists(dataDir))
        {
            var previousRoot = Paths.DataRoot;
            if (!string.Equals(dataDir, Paths.DataRoot, StringComparison.OrdinalIgnoreCase))
                Log.Info($"Папка данных: {Paths.DataRoot} → {dataDir}");
            Paths.SetDataRoot(dataDir);
            MigrateDatabaseFromPreviousRoot(Paths, previousRoot);
        }

        Paths.EnsureCreated();
        Log.Configure(Paths.LogsDir,
            Settings.Get("debugMode", false) ? 0 : (int)ParseLevel(Settings.Get("logLevel", "info")),
            mirrorConsole: true,
            retentionDays: Settings.Get("logRetentionDays", 14));

        Db = new Database.DatabaseService(Paths);
        Instances = new Instances.InstanceService(Paths);
        Groups = new Groups.GroupService(Paths);
        Java = new Java.JavaService(Paths, Settings);
        NullLauncher.Java.JavaService.Bind(this);

        Versions = new Versions.VersionService(Paths, Settings);
        NullLauncher.Versions.VersionService.Bind(this);
        Downloads = new Downloads.DownloadService(this);
        Provisioner = new Minecraft.FileProvisioner(Paths, Versions, Downloads);
        Launch = new Minecraft.LaunchService(this, Provisioner);
        Accounts = new Accounts.AccountService(this);
        Skins = new Skins.SkinService(this);
        Discord = new DiscordPresenceService(this);
        Media = new NullLauncher.Media.MediaService();
        Auth = new NullLauncher.Auth.AuthService(this);

        RegisterAll();
        Settings.Changed += (_, e) => Notify?.Invoke("settings.changed", e.Snapshot);

        // Rich Presence: стартуем после регистрации IPC, чтобы видно было «В лаунчере»
        Discord.Start();
    }

    /// <summary>
    /// При смене папки данных лаунчер раньше просто начинал с пустой базой: аккаунты, группы,
    /// скины и история запусков пропадали. Теперь база (и папка скинов) переносится в новый корень,
    /// если там ещё нет своей базы.
    /// </summary>
    private static void MigrateDatabaseFromPreviousRoot(AppPaths paths, string previousRoot)
    {
        var source = Path.Combine(previousRoot, "database", "launcher.db");
        var target = paths.DatabaseFile;
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase)) return;
        if (!File.Exists(source) || File.Exists(target)) return;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // SQLite backup, а не копирование файла: база работает в WAL и без checkpoint неполна
            using (var src = new Microsoft.Data.Sqlite.SqliteConnection(
                       $"Data Source={source};Mode=ReadOnly;Pooling=False"))
            using (var dst = new Microsoft.Data.Sqlite.SqliteConnection(
                       $"Data Source={target};Pooling=False"))
            {
                src.Open();
                dst.Open();
                src.BackupDatabase(dst);
            }
            Log.Info($"База перенесена в новую папку данных: {source} → {target}");
        }
        catch (Exception ex)
        {
            Log.Warn($"Не удалось перенести базу в новую папку данных: {ex.Message}");
            return;
        }

        // скины офлайн-аккаунтов лежат рядом с базой и привязаны к её записям
        var oldSkins = Path.Combine(previousRoot, "skins");
        if (!Directory.Exists(oldSkins) || Directory.Exists(paths.SkinsDir)) return;
        try
        {
            CopyDirectory(oldSkins, paths.SkinsDir);
            Log.Info("Скины перенесены в новую папку данных");
        }
        catch (Exception ex) { Log.Warn($"Скины не перенесены: {ex.Message}"); }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(dst, Path.GetRelativePath(src, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    private static LogLevel ParseLevel(string s) => s.ToLowerInvariant() switch
    {
        "debug" => LogLevel.Debug,
        "warn" or "warning" => LogLevel.Warn,
        "error" => LogLevel.Error,
        _ => LogLevel.Info,
    };

    private void RegisterAll()
    {
        Modules.SystemIpc.Register(Router, this);
        Modules.HorizonIpc.Register(Router, this);
        Modules.SettingsIpc.Register(Router, this);
        NullLauncher.Instances.InstanceIpc.Register(Router, this);
        NullLauncher.Groups.GroupIpc.Register(Router, this);
        Modules.StorageIpc.Register(Router, this);
        NullLauncher.Java.JavaIpc.Register(Router, this);
        NullLauncher.Versions.VersionsIpc.Register(Router, this);
        NullLauncher.Downloads.DownloadsIpc.Register(Router, this);
        NullLauncher.Minecraft.LaunchIpc.Register(Router, this);
        NullLauncher.Accounts.AccountsIpc.Register(Router, this);
        NullLauncher.Content.ContentIpc.Register(Router, this);
        NullLauncher.Modrinth.ModrinthIpc.Register(Router, this);
        NullLauncher.Backups.BackupIpc.Register(Router, this);
        NullLauncher.Modules.ExtrasIpc.Register(Router, this);
        NullLauncher.Instances.InstanceExtrasIpc.Register(Router, this);
        NullLauncher.Worlds.WorldsIpc.Register(Router, this);
        NullLauncher.Servers.ServersIpc.Register(Router, this);
        NullLauncher.Logs.LogsIpc.Register(Router, this);
        NullLauncher.News.NewsIpc.Register(Router, this);
        NullLauncher.Skins.SkinsIpc.Register(Router, this);
        NullLauncher.Stats.StatsIpc.Register(Router, this);
        NullLauncher.Media.MediaIpc.Register(Router, this);
        NullLauncher.Auth.AuthIpc.Register(Router, this);
    }

    /// <summary>Всплывающее уведомление в UI.</summary>
    public void NotifyUser(string type, string title, string? message = null, object? actions = null)
        => Notify?.Invoke("notify", new { type, title, message, actions });

    public void Emit(string @event, object? data) => Notify?.Invoke(@event, data);
}
