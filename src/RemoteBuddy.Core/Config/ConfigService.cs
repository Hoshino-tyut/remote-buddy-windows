// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;

namespace RemoteBuddy.Core.Config;

public class ConfigService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly object _lock = new();
    private readonly string _configFilePath;
    private readonly string _backupFilePath;
    private bool _hasSaveFailure;

    public string ConfigFilePath => _configFilePath;

    public AppConfig Current { get; private set; }
    public bool HasSaveFailure => Volatile.Read(ref _hasSaveFailure);
    public event Action? SaveFailureChanged;

    public ConfigService(string? customPath = null)
    {
        if (!string.IsNullOrEmpty(customPath))
        {
            _configFilePath = customPath;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            string dir = Path.Combine(appData, "RemoteBuddy");
            Directory.CreateDirectory(dir);
            _configFilePath = Path.Combine(dir, "config.json");
        }

        _backupFilePath = _configFilePath + ".bak";
        Current = Load();
    }

    public static bool ReadDiagnosticLoggingEnabled(string? customPath = null)
    {
        string configPath;
        if (!string.IsNullOrEmpty(customPath))
        {
            configPath = customPath;
        }
        else
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            configPath = Path.Combine(appData, "RemoteBuddy", "config.json");
        }

        foreach (string candidate in new[] { configPath, configPath + ".bak" })
        {
            try
            {
                if (!File.Exists(candidate)) continue;
                string json = File.ReadAllText(candidate);
                if (string.IsNullOrWhiteSpace(json)) continue;

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(prop.Name, nameof(AppConfig.DiagnosticLoggingEnabled), StringComparison.OrdinalIgnoreCase))
                    {
                        if (prop.Value.ValueKind == JsonValueKind.True) return true;
                        if (prop.Value.ValueKind == JsonValueKind.False) return false;
                    }
                }

                return true;
            }
            catch
            {
                // Ignore read/parse errors and try backup or default to enabled without triggering AppLogger.
            }
        }

        return true;
    }

    public AppConfig Load()
    {
        AppConfig config;
        bool saveFailureChanged;
        lock (_lock)
        {
            config = LoadLocked(out saveFailureChanged);
        }
        if (saveFailureChanged) SaveFailureChanged?.Invoke();
        return config;
    }

    private AppConfig LoadLocked(out bool saveFailureChanged)
    {
        saveFailureChanged = false;
        bool hasMain = File.Exists(_configFilePath);
        if (hasMain && TryLoadFile(_configFilePath, out var config))
        {
            Current = config;
            AppLogger.Info($"Configuration loaded from {_configFilePath}. Devices: {Current.Devices.Count}, Selected: {Current.SelectedDeviceId ?? "none"}", "ConfigService");
            return Current;
        }

        // If main file exists but failed to load, quarantine it immediately
        // so subsequent saves or backups do not overwrite valid backups with corrupted data
        if (hasMain)
        {
            string corruptPath = _configFilePath + $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                File.Move(_configFilePath, corruptPath, overwrite: true);
                AppLogger.Warn($"Preserved corrupt config file as {corruptPath}", "ConfigService");
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not move corrupt config file: {ex.Message}", "ConfigService");
            }
        }

        // Fallback to backup if main file was corrupt or missing
        if (File.Exists(_backupFilePath))
        {
            if (TryLoadFile(_backupFilePath, out var backupConfig))
            {
                AppLogger.Warn($"Configuration restored from backup {_backupFilePath}", "ConfigService");
                Current = backupConfig;
                SaveLocked(out saveFailureChanged);
                return Current;
            }

            string corruptBackup = _backupFilePath + $".corrupt.{DateTime.UtcNow:yyyyMMddHHmmss}";
            try
            {
                File.Move(_backupFilePath, corruptBackup, overwrite: true);
                AppLogger.Warn($"Preserved corrupt backup file as {corruptBackup}", "ConfigService");
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"Could not move corrupt backup file: {ex.Message}", "ConfigService");
            }
        }

        Current = new AppConfig();
        AppLogger.Info($"Initialized default configuration for {_configFilePath}", "ConfigService");
        return Current;
    }

    private static bool TryLoadFile(string path, out AppConfig config)
    {
        try
        {
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json))
            {
                config = null!;
                return false;
            }

            // 旧配置里可能存着已被移除的型号名（如小米系列）。
            // 默认的枚举转换器遇到未定义的名字会抛异常，导致整份配置被丢弃 ——
            // 那样用户会一次性丢掉所有设备与按键映射，代价远超收益。
            // 这里先把它们改写成「未知型号」，让配置照常加载。
            json = SanitizeRemovedModelTypes(json);

            var parsed = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
            if (parsed != null)
            {
                if (!Enum.IsDefined(parsed.ColorMode)) parsed.ColorMode = ColorMode.System;
                parsed.VoiceInput ??= new();
                parsed.CustomApplications ??= new();

                // 第 2 版：默认不再开机自启。旧配置里若开着，这里关掉，
                // 由程序启动时把已经登记的计划任务一并删掉。
                if (parsed.Version < 2)
                {
                    parsed.Version = 2;
                    parsed.LaunchAtStartup = false;
                }

                parsed.Devices = KeepOnlyOneDevice(
                    DeduplicateDevices(parsed.Devices ?? new(), parsed.SelectedDeviceId),
                    parsed.SelectedDeviceId);
                foreach (var dev in parsed.Devices)
                {
                    // 旧配置里存的是系统蓝牙名（"Chromecast Remote"）。界面上统一叫
                    // 「谷歌遥控器」，这里在读盘时就把存量名字收敛掉，不用等用户重新配对。
                    string normalized = RemoteDevice.NormalizeDisplayName(dev.Name, dev.ModelType);
                    if (!string.Equals(dev.Name, normalized, StringComparison.Ordinal))
                    {
                        AppLogger.Info(
                            $"遥控器名称统一为「{normalized}」（原为「{dev.Name}」）",
                            "Config");
                        dev.Name = normalized;
                    }

                    dev.ApplicationButtonProfiles ??= [];
                    foreach (var profile in dev.ApplicationButtonProfiles)
                    {
                        profile.Overrides ??= [];
                        string? derivedPfn = ApplicationButtonProfile.GetPackageFamilyNameFromPath(profile.ExecutablePath);
                        if (string.IsNullOrEmpty(profile.PackageFamilyName))
                        {
                            if (derivedPfn != null)
                            {
                                profile.PackageFamilyName = derivedPfn;
                                AppLogger.Info(
                                    $"Upgraded app mapping to PFN: exe={profile.ExecutablePath}, pfn={derivedPfn}",
                                    "KeyMapping");
                            }
                        }
                        else if (profile.PackageFamilyName.Contains("__", StringComparison.Ordinal) &&
                                 derivedPfn != null &&
                                 !string.Equals(profile.PackageFamilyName, derivedPfn, StringComparison.OrdinalIgnoreCase))
                        {
                            // Older builds stored the whole WindowsApps folder name
                            // ({Name}_{Version}_{Arch}__{PublisherId}) as the PFN, which
                            // never matches GetPackageFamilyName at runtime.
                            AppLogger.Info(
                                $"Repaired stale app mapping PFN: exe={profile.ExecutablePath}, " +
                                $"from={profile.PackageFamilyName}, to={derivedPfn}",
                                "KeyMapping");
                            profile.PackageFamilyName = derivedPfn;
                        }
                    }
                    if (dev.Mappings == null || dev.Mappings.Count == 0)
                    {
                        dev.Mappings = RemoteDevice.CreateDefaultMappings(dev.ModelType);
                    }
                    else
                    {
                        foreach (var mapping in dev.Mappings)
                        {
                            mapping.MigrateLegacyIfNeeded();
                        }
                    }
                }
                config = parsed;
                return true;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to parse config file at {path}", ex, "ConfigService");
        }

        config = null!;
        return false;
    }

    /// <summary>
    /// 已从枚举中移除的型号名。旧配置文件里若还留着，直接反序列化会抛异常，
    /// 进而导致整份配置被当作损坏而丢弃 —— 连带丢掉所有设备与按键映射。
    /// 这里把它们原地改写成「未知型号」，让配置照常加载。
    /// </summary>
    private static readonly string[] RemovedModelTypeNames =
    [
        "XiaomiRC001",
        "XiaomiRC003",
        "XiaomiARN9",
        // 这一版只保留 Chromecast，剩下两种型号名同样要能读进来。
        "GoogleGY3LE",
        "T1Remote"
    ];

    private static string SanitizeRemovedModelTypes(string json)
    {
        foreach (string removed in RemovedModelTypeNames)
        {
            // 配置文件里枚举以字符串形式保存（JsonStringEnumConverter）。
            json = json.Replace($"\"{removed}\"", "\"Unknown\"", StringComparison.Ordinal);
        }
        return json;
    }

    /// <summary>
    /// 程序只绑一台遥控器。旧配置里若存了多台，只留下「当前选中」的那一台；
    /// 没选中就优先留能认出型号的，再不行留第一台。丢掉的那些设备带着它们的映射，
    /// 所以这里只做筛选，不动留下来的那台。
    /// </summary>
    public static List<RemoteDevice> KeepOnlyOneDevice(IEnumerable<RemoteDevice> devices, string? preferredSelectedId = null)
    {
        var list = (devices ?? []).Where(d => d != null).ToList();
        if (list.Count <= 1) return list;

        RemoteDevice keep =
            list.FirstOrDefault(d => !string.IsNullOrEmpty(preferredSelectedId) &&
                                     string.Equals(d.Id, preferredSelectedId, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(d => d.ModelType != RemoteModelType.Unknown)
            ?? list[0];
        AppLogger.Info(
            $"配置里有 {list.Count} 台遥控器，只保留一台（{keep.Name ?? keep.Id}）",
            "ConfigService");
        return [keep];
    }

    public static List<RemoteDevice> DeduplicateDevices(IEnumerable<RemoteDevice> devices, string? preferredSelectedId = null)
    {
        var result = new List<RemoteDevice>();
        var byAddress = new Dictionary<ulong, int>();
        var byId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var dev in devices)
        {
            if (dev == null) continue;

            int existingIndex = -1;
            if (dev.BluetoothAddress != 0 && byAddress.TryGetValue(dev.BluetoothAddress, out int addrIdx))
            {
                existingIndex = addrIdx;
            }
            else if (dev.BluetoothAddress == 0 && !string.IsNullOrEmpty(dev.Id) && byId.TryGetValue(dev.Id, out int idIdx))
            {
                existingIndex = idIdx;
            }
            else if (dev.BluetoothAddress == 0 && string.IsNullOrEmpty(dev.Id) && result.Contains(dev))
            {
                continue;
            }

            if (existingIndex < 0)
            {
                int idx = result.Count;
                result.Add(dev);
                if (dev.BluetoothAddress != 0) byAddress[dev.BluetoothAddress] = idx;
                else if (!string.IsNullOrEmpty(dev.Id)) byId[dev.Id] = idx;
                continue;
            }

            var existing = result[existingIndex];
            bool preferIncoming = !string.IsNullOrEmpty(preferredSelectedId) &&
                string.Equals(dev.Id, preferredSelectedId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(existing.Id, preferredSelectedId, StringComparison.OrdinalIgnoreCase);

            if (preferIncoming)
            {
                if ((dev.Mappings == null || dev.Mappings.Count == 0) && existing.Mappings is { Count: > 0 })
                {
                    dev.Mappings = existing.Mappings;
                }
                dev.ContainerId ??= existing.ContainerId;
                result[existingIndex] = dev;
            }
            else
            {
                if ((existing.Mappings == null || existing.Mappings.Count == 0) && dev.Mappings is { Count: > 0 })
                {
                    existing.Mappings = dev.Mappings;
                }
                existing.ContainerId ??= dev.ContainerId;
            }
        }

        return result;
    }

    public RemoteDevice UpsertDevice(RemoteDevice device, bool select = true, bool save = true)
    {
        ArgumentNullException.ThrowIfNull(device);
        RemoteDevice canonical;
        bool saveFailureChanged = false;
        lock (_lock)
        {
            canonical = UpsertDeviceLocked(Current, device, select);
            if (save)
            {
                SaveLocked(out saveFailureChanged);
            }
        }
        if (saveFailureChanged) SaveFailureChanged?.Invoke();
        return canonical;
    }

    private static RemoteDevice UpsertDeviceLocked(AppConfig config, RemoteDevice device, bool select)
    {
        RemoteDevice canonical;
        if (string.IsNullOrEmpty(device.Id))
        {
            device.Id = device.BluetoothAddress != 0
                ? device.BluetoothAddress.ToString("X12")
                : Guid.NewGuid().ToString("N");
        }

        var existing = config.Devices.FirstOrDefault(d => d.MatchesPhysicalDevice(device));
        if (existing != null)
        {
            if (!string.IsNullOrWhiteSpace(device.Name)) existing.Name = device.Name;
            if (device.ModelType != RemoteModelType.Unknown) existing.ModelType = device.ModelType;
            if (device.ContainerId.HasValue) existing.ContainerId = device.ContainerId;
            if (!string.IsNullOrEmpty(device.HidDevicePath))
            {
                existing.HidDevicePath = device.HidDevicePath;
                existing.HidUsagePage = device.HidUsagePage;
                existing.HidUsage = device.HidUsage;
                existing.HidReportLength = device.HidReportLength;
                existing.HidCaptureStatus = device.HidCaptureStatus;
            }
            if (existing.Mappings == null || existing.Mappings.Count == 0)
            {
                existing.Mappings = device.Mappings is { Count: > 0 }
                    ? device.Mappings
                    : RemoteDevice.CreateDefaultMappings(existing.ModelType);
            }

            config.Devices.RemoveAll(d => !ReferenceEquals(d, existing) && d.MatchesPhysicalDevice(device));
            canonical = existing;
        }
        else
        {
            if (device.Mappings == null || device.Mappings.Count == 0)
            {
                device.Mappings = RemoteDevice.CreateDefaultMappings(device.ModelType);
            }
            // 只绑一台遥控器：新连上的这台直接顶替原来那台，不留第二份。
            if (config.Devices.Count > 0)
            {
                AppLogger.Info(
                    $"更换绑定的遥控器：{config.Devices[0].Name ?? config.Devices[0].Id} → {device.Name ?? device.Id}",
                    "ConfigService");
            }
            config.Devices.Clear();
            config.Devices.Add(device);
            canonical = device;
        }

        if (select)
        {
            config.SelectedDeviceId = canonical.Id;
        }
        return canonical;
    }

    public bool TrySaveOnboarding(VoiceInputConfig? voice, RemoteDevice? device, bool? completed, out RemoteDevice? savedDevice)
    {
        bool saved;
        bool saveFailureChanged;
        savedDevice = null;
        lock (_lock)
        {
            var draft = CreateSnapshot(Current);
            Apply(draft);
            saved = SaveLocked(out saveFailureChanged, CreateSnapshot(draft));
            if (saved) savedDevice = Apply(Current);
        }
        if (saveFailureChanged) SaveFailureChanged?.Invoke();
        return saved;

        RemoteDevice? Apply(AppConfig config)
        {
            if (completed is true) config.HasCompletedOnboarding = true;
            if (completed.HasValue) config.HasSkippedOnboarding = !completed.Value;
            if (voice != null)
            {
                config.VoiceInput.TriggerMode = voice.TriggerMode;
                config.VoiceInput.SendEnterAfterInsert = voice.SendEnterAfterInsert;
                config.VoiceInput.Hotwords = voice.Hotwords;
            }
            return device == null ? null : UpsertDeviceLocked(config, device, select: true);
        }
    }

    public void Update(Action<AppConfig> mutator, bool save = true)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        bool saveFailureChanged = false;
        lock (_lock)
        {
            mutator(Current);
            if (save)
            {
                SaveLocked(out saveFailureChanged);
            }
        }
        if (saveFailureChanged) SaveFailureChanged?.Invoke();
    }

    public bool Save()
    {
        bool succeeded;
        bool saveFailureChanged;
        lock (_lock)
        {
            succeeded = SaveLocked(out saveFailureChanged);
        }
        if (saveFailureChanged) SaveFailureChanged?.Invoke();
        return succeeded;
    }

    private bool SaveLocked(out bool saveFailureChanged, AppConfig? snapshot = null)
    {
        bool succeeded = TryWriteSnapshotLocked(snapshot);
        bool hasFailure = !succeeded;
        saveFailureChanged = _hasSaveFailure != hasFailure;
        Volatile.Write(ref _hasSaveFailure, hasFailure);
        return succeeded;
    }

    private bool TryWriteSnapshotLocked(AppConfig? snapshot = null)
    {
        string tempFile = _configFilePath + $".{Guid.NewGuid():N}.tmp";
        bool cleanupNeeded = true;
        try
        {
            snapshot ??= CreateSnapshot(Current);
            string? dir = Path.GetDirectoryName(_configFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string json = JsonSerializer.Serialize(snapshot, JsonOptions);
            File.WriteAllText(tempFile, json);

            if (File.Exists(_configFilePath))
            {
                try
                {
                    File.Replace(tempFile, _configFilePath, _backupFilePath, ignoreMetadataErrors: true);
                    cleanupNeeded = false;
                }
                catch (Exception ex) when (ex is IOException or PlatformNotSupportedException)
                {
                    AppLogger.Warn($"File.Replace failed ({ex.Message}), falling back to direct copy", "ConfigService");
                    File.Copy(_configFilePath, _backupFilePath, overwrite: true);
                    File.Move(tempFile, _configFilePath, overwrite: true);
                    cleanupNeeded = false;
                }
            }
            else
            {
                File.Move(tempFile, _configFilePath, overwrite: true);
                cleanupNeeded = false;
                try
                {
                    File.Copy(_configFilePath, _backupFilePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    // 主配置已经写入成功；备份没写进去只影响「配置恢复」这一个场景，必须留痕。
                    AppLogger.Warn($"配置备份更新失败：{ex.Message}", "ConfigService");
                }
            }

            AppLogger.Info($"Configuration safely saved to {_configFilePath}", "ConfigService");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"Failed to save configuration to {_configFilePath}", ex, "ConfigService");
            return false;
        }
        finally
        {
            if (cleanupNeeded && File.Exists(tempFile))
            {
                try { File.Delete(tempFile); } catch { /* 清理路径：失败可忽略 */ }
            }
        }
    }

    private static AppConfig CreateSnapshot(AppConfig source)
    {
        var voice = source.VoiceInput ?? new VoiceInputConfig();
        return new AppConfig
        {
            Version = source.Version,
            Language = source.Language,
            ColorMode = source.ColorMode,
            LaunchAtStartup = source.LaunchAtStartup,
            StartupEntryCleanupDone = source.StartupEntryCleanupDone,
            MinimizeToTrayOnClose = source.MinimizeToTrayOnClose,
            DiagnosticLoggingEnabled = source.DiagnosticLoggingEnabled,
            HideAllActionFeedback = source.HideAllActionFeedback,
            HideSuccessActionFeedback = source.HideSuccessActionFeedback,
            HasCompletedOnboarding = source.HasCompletedOnboarding,
            HasSkippedOnboarding = source.HasSkippedOnboarding,
            VoiceAutoStopMinutes = source.VoiceAutoStopMinutes,
            VerboseProtocolLogging = source.VerboseProtocolLogging,
            SelectedDeviceId = source.SelectedDeviceId,
            VoiceInput = new VoiceInputConfig
            {
                TriggerMode = voice.TriggerMode,
                SendEnterAfterInsert = voice.SendEnterAfterInsert,
                Hotwords = voice.Hotwords != null ? new List<string>(voice.Hotwords) : new()
            },
            AppIntegrations = source.AppIntegrations != null
                ? new Dictionary<string, bool>(source.AppIntegrations)
                : new(),
            CustomApplications = (source.CustomApplications ?? [])
                .Select(app => app.Clone())
                .ToList(),
            Devices = DeduplicateDevices(source.Devices ?? [], source.SelectedDeviceId)
                .Select(d => new RemoteDevice
                {
                    Id = d.Id,
                    BluetoothAddress = d.BluetoothAddress,
                    ContainerId = d.ContainerId,
                    Name = d.Name,
                    ModelType = d.ModelType,
                    Gain = d.Gain,
                    VoiceButtonMode = d.VoiceButtonMode,
                    ApplicationButtonProfiles = d.ApplicationButtonProfiles.Select(profile => profile.Clone()).ToList(),
                    Mappings = (d.Mappings ?? [])
                        .Select(m => m.Clone())
                        .ToList()
                })
                .ToList()
        };
    }
}
