// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.IO;
using System.Windows;
using RemoteBuddy.App.ViewModels;
using RemoteBuddy.App.Views;
using RemoteBuddy.Core.Config;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Platform.Windows.Bluetooth;
using RemoteBuddy.Platform.Windows.Input;
using RemoteBuddy.Platform.Windows.Services;

namespace RemoteBuddy.App;

public partial class App : Application
{
    private const string ShowWindowEventName = @"Local\RemoteBuddy.Windows.ShowWindow";

    /// <summary>
    /// 进程内计时起点，冷启动指标全部以它为基准。
    /// 静态字段在 App 类型首次被碰到时就初始化，早于任何窗口与模型加载。
    /// </summary>
    private static readonly long StartupTicks = Stopwatch.GetTimestamp();

    /// <summary>距进程内计时起点过了多少毫秒。</summary>
    internal static long ElapsedSinceStartupMs() =>
        (long)((Stopwatch.GetTimestamp() - StartupTicks) * 1000.0 / Stopwatch.Frequency);

    private ConfigService? _configService;
    private MultiRemoteBluetoothManager? _bluetoothManager;
    private MainViewModel? _mainViewModel;
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _showWindowWait;
    private VoiceHudWindow? _voiceHud;
    private bool _speechLoadStarted;

    /// <summary>同一时间只允许一个引擎重建在跑。解码线程发现问题会直接喊，可能同时几个人喊。</summary>
    private int _recognizerRebuilding;

    /// <summary>重建失败后的冷却截止时刻（<see cref="Environment.TickCount64"/>）。</summary>
    private long _recognizerRetryAfterMs;

    /// <summary>是否已经排了「冷却到点再试」的定时唤醒，避免并发失败排出一堆等待。</summary>
    private int _recognizerRetryScheduled;

    /// <summary>退出时取消排着的重试唤醒。</summary>
    private readonly CancellationTokenSource _recognizerRetryCts = new();

    /// <summary>重建失败后的冷却时长：30 秒。</summary>
    internal const long SpeechRecognizerRetryCooldownMs = 30_000;

    /// <summary>
    /// 接线语音提示浮层。浮层窗口只创建一次、反复复用，
    /// 且永不抢焦点——抢焦点会让识别结果打进浮层而不是用户正在输入的窗口。
    /// </summary>
    private void WireVoiceHud()
    {
        if (_mainViewModel is null) return;

        _voiceHud = new VoiceHudWindow();

        // 开始、识别中、结束三个事件都带操作编号：浮层据此忽略过期回调，
        // 旧回调不会改动当前浮层。浮层只展示状态，不写剪贴板、不发按键。
        _mainViewModel.VoiceHudSessionStarted += operationId => _voiceHud.BeginSession(operationId);
        _mainViewModel.VoiceHudLevelChanged += level => _voiceHud.PushLevel(level);
        _mainViewModel.VoiceHudRecognizing += operationId => _voiceHud.BeginRecognizing(operationId);
        _mainViewModel.VoiceHudSessionEnded += result => _voiceHud.EndSession(result);
    }

    /// <summary>
    /// 尝试创建本地语音识别引擎。任何失败都只记日志并返回 null，
    /// 让程序退回原版行为，绝不因模型问题而启动不了。
    ///
    /// 引擎挂的 <see cref="LocalSpeechRecognizerOptions.OnFaulted"/> 是「崩了叫我」：
    /// 崩过的原生句柄不可用，只能整个换掉（见 <see cref="OnSpeechRecognizerFaulted"/>）。
    /// </summary>
    private RemoteBuddy.Platform.Windows.Audio.LocalSpeechRecognizer? TryCreateSpeechRecognizer()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory;
            string modelDir = Path.Combine(baseDir, "models", LocalSpeechModelFolder);

            if (!Directory.Exists(modelDir))
            {
                AppLogger.Warn($"未找到语音模型目录：{modelDir}", "App");
                return null;
            }

            var loadWatch = Stopwatch.StartNew();
            var recognizer = new RemoteBuddy.Platform.Windows.Audio.LocalSpeechRecognizer(
                new RemoteBuddy.Platform.Windows.Audio.LocalSpeechRecognizerOptions
                {
                    ModelDirectory = modelDir,
                    NumThreads = 4,
                    Hotwords = Services.HotwordService.Load(),
                    OnFaulted = OnSpeechRecognizerFaulted,
                });
            loadWatch.Stop();

            // 这行是冷启动唯一的量化依据：167MB 模型进内存 + ONNX 会话初始化的真实成本。
            // 想知道「降线程数」「换 mmap」有没有用，就看这个数字变不变。
            AppLogger.Info($"本地语音识别引擎已就绪：加载耗时 {loadWatch.ElapsedMilliseconds}ms，{modelDir}", "App");
            return recognizer;
        }
        catch (Exception ex)
        {
            AppLogger.Error("本地语音识别引擎加载失败", ex, "App");
            return null;
        }
    }

    private const string LocalSpeechModelFolder =
        "sherpa-onnx-x-asr-zipformer-transducer-zh-en-punct-int8-2026-06-03";

    /// <summary>
    /// 模型不在就下回来。装好了返回 true，取消或失败返回 false。
    ///
    /// 模型约 167MB，塞进安装包会把包撑到 190MB 以上，所以改成首次运行下载一次。
    /// 之后的启动只做一次文件检查，不联网。
    /// </summary>
    private async Task<bool> EnsureSpeechModelAsync()
    {
        if (Services.ModelProvisioner.IsReady()) return true;

        AppLogger.Info($"语音模型未就位（{Services.ModelProvisioner.MissingReason()}），开始下载", "App");

        var window = new ModelDownloadWindow();
        bool installed = await window.RunAsync();

        if (!installed)
        {
            AppLogger.Warn("模型没下成，本次运行不启用语音输入；下次启动会再试", "App");
            return false;
        }

        AppLogger.Info($"语音模型下载完成：{Services.ModelProvisioner.ModelDirectory}", "App");
        return true;
    }

    /// <summary>
    /// 重新读热词清单，重建识别引擎并换上去。返回给界面看的一句话。
    ///
    /// 热词只在引擎初始化时读一次（引擎的硬限制：热词是解码时挂上去的自动机），
    /// 所以「改完立刻生效」只能靠重建引擎。重建在后台跑，约三秒，
    /// 旧引擎撑到新引擎换上去为止 —— 中间这段时间语音输入照常可用。
    /// </summary>
    private async Task<HotwordReloadResult> ReloadHotwordsAsync()
    {
        if (_bluetoothManager is null) return new(false, "程序还没启动完，稍后再试。");

        int count = Services.HotwordService.CountWords();
        try
        {
            var recognizer = await Task.Run(TryCreateSpeechRecognizer);
            if (recognizer is null) return new(false, "识别引擎重建失败，热词没换。详情看日志。");

            var previous = _bluetoothManager.AttachSpeechRecognizer(recognizer);
            DisposeRecognizerInBackground(previous);

            AppLogger.Info($"热词已重新加载：{count} 个词", "App");
            return new(true, count == 0
                ? "已重新加载：清单是空的，现在不启用热词。"
                : $"已重新加载，{count} 个热词立刻生效。");
        }
        catch (Exception ex)
        {
            AppLogger.Error("重新加载热词失败", ex, "App");
            return new(false, "重新加载失败，详情看日志。");
        }
    }


    private async void OnStartup(object sender, StartupEventArgs e)
    {
        if (e.Args is ["--release-smoke-test"])
        {
            // 自检失败必须留痕：这条命令是界面程序，没有控制台，
            // 关掉日志等于失败原因写着写着就没了 —— 曾经出过一次偶发失败，
            // 只拿到退出码 1，什么都查不到。
            AppLogger.Initialize(isEnabled: true);
            RunReleaseSmokeTest();
            return;
        }

        bool isCaptureWorker = e.Args.FirstOrDefault() == "--chromecast-worker";
        bool noLogArg = e.Args.Any(a => string.Equals(a, "--no-log", StringComparison.OrdinalIgnoreCase));
        // Persist capture diagnostics only in the main process, which applies the live setting.
        bool loggingEnabled = !isCaptureWorker && !noLogArg && ConfigService.ReadDiagnosticLoggingEnabled();
        AppLogger.Initialize(isEnabled: loggingEnabled);
        AppLogger.Info($"=== Application Starting (PID: {Environment.ProcessId}, app_version={AboutViewModel.ResolveAppVersion()}) ===", "App");
        AppLogger.Info($"OS: {Environment.OSVersion}, SystemUptimeSeconds: {Environment.TickCount64 / 1000}, .NET Runtime: {Environment.Version}", "App");

        if (TryRunChromecastWorker(e.Args))
        {
            Shutdown();
            return;
        }

        var mutex = new Mutex(false, @"Local\RemoteBuddy.Windows.Main");
        bool elevationRelaunch = Array.Exists(e.Args, arg =>
            string.Equals(arg, BluetoothAdapterHelper.ElevationRelaunchArgument, StringComparison.OrdinalIgnoreCase));
        try
        {
            if (!mutex.WaitOne(elevationRelaunch ? TimeSpan.FromSeconds(15) : TimeSpan.Zero))
            {
                mutex.Dispose();
                bool signaled = SignalExistingInstance(ShowWindowEventName);
                AppLogger.Info($"Remote Buddy is already running in this Windows session; signaled window restore={signaled}.", "App");
                Shutdown(0);
                return;
            }
        }
        catch (AbandonedMutexException)
        {
            // The previous instance stopped without releasing ownership.
        }
        _instanceMutex = mutex;

        // Global unhandled exception handlers for diagnostic logging
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                AppLogger.Error("AppDomain UnhandledException", ex, "App");
            }
            else
            {
                AppLogger.Error($"AppDomain UnhandledException object: {args.ExceptionObject}", component: "App");
            }
            ReleaseKeysOnCrash();
            AppLogger.Flush();
        };

        DispatcherUnhandledException += (s, args) =>
        {
            AppLogger.Error("DispatcherUnhandledException encountered", args.Exception, "App");
            ReleaseKeysOnCrash();
            AppLogger.Flush();
        };

        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            AppLogger.Error("TaskScheduler UnobservedTaskException", args.Exception, "App");
            args.SetObserved();
        };

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

        // Prevent shutdown when modal onboarding dialog closes
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        _configService = new ConfigService();
        RemoteBuddy.App.Resources.UiTheme.Apply(this, _configService.Current.UseDarkTheme);

        // 协议级明细（蓝牙 + ETW）默认不写盘，一天能刷上万行。排障时在通用页打开。
        AppLogger.QuietProtocolLogs = !_configService.Current.VerboseProtocolLogging;

        // 本地语音识别引擎。模型缺失或加载失败时返回 null，
        // 此时语音输入不可用，程序其余功能（按键映射等）照常运行，而不是启动失败。
        // 语音识别引擎要加载 3 秒左右，这一步挪到窗口显示之后再做（见 LoadSpeechRecognizerAsync），
        // 否则用户点图标到看见界面要白等三秒多。
        _bluetoothManager = new MultiRemoteBluetoothManager(
            () => _configService.Current.VoiceAutoStopMinutes);
        _mainViewModel = new MainViewModel(_configService, _bluetoothManager);

        // 热词：界面上的「编辑」和「重新加载」都走这两个钩子。
        // 编辑用系统默认程序打开用户目录那份清单；重新加载要重建引擎，所以是异步的。
        _mainViewModel.GeneralVm.HotwordEditor = Services.HotwordService.OpenInEditor;
        _mainViewModel.GeneralVm.HotwordReloader = ReloadHotwordsAsync;

        // 开机自启按配置里想要的状态对齐一次真实状态。
        //
        // 卸载程序会删掉计划任务，而配置留在用户目录：重装之后就是「界面说开着、
        // 系统里其实没有」，既不自动启动，点开关也只会在「关」上失败一次（删一个
        // 不存在的任务），然后被拨回「开」—— 用户抱怨的正是这个。
        // 这里在后台补登一次；补不上就如实把开关拨到真实的一面，不装成功。
        _ = ReconcileStartupRegistrationAsync();

        var mainWindow = new MainWindow { DataContext = _mainViewModel };
        MainWindow = mainWindow;

        // Ensure HWND is initialized so RawInputReceiver is active for onboarding
        new System.Windows.Interop.WindowInteropHelper(mainWindow).EnsureHandle();

        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
            _showWindowWait = ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                (_, timedOut) =>
                {
                    if (timedOut) return;
                    try
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (Windows.OfType<OnboardingWindow>().FirstOrDefault(w => w.IsVisible) is { } wizard)
                            {
                                if (wizard.WindowState == WindowState.Minimized) wizard.WindowState = WindowState.Normal;
                                wizard.Activate();
                                return;
                            }
                            if (MainWindow is MainWindow mw && _configService?.Current.NeedsInitialOnboarding == false)
                            {
                                mw.RestoreWindow();
                            }
                        });
                    }
                    catch { /* 清理路径：失败可忽略 */ }
                },
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            AppLogger.Warn($"Failed to register single-instance activation wait handle: {ex.Message}", "App");
        }

        _mainViewModel.RequestOpenWizard += ShowWizardWindow;
        _mainViewModel.RequestOpenNewRemoteProbe += owner => ShowNewRemoteProbeWindow(owner as Window);
        WireVoiceHud();
        _mainViewModel.RefreshInputSources();

        bool showedInitialSetup = _configService.Current.NeedsInitialOnboarding;
        var startupWizardMode = GetStartupWizardMode(showedInitialSetup, null);
        if (showedInitialSetup)
        {
            AppLogger.Info("First-time setup detected: opening Onboarding wizard", "App");

            // 向导第 4 步是「按住语音键说一句话」，而这套引擎原本要等向导关掉之后才加载，
            // 于是那一步永远过不去、只剩「跳过设置」一条路。第一次运行就先把模型下好、
            // 引擎挂上，再开向导。
            // 下载期间只有下载窗一个窗口，必须先关掉「最后一个窗口关闭就退出」的默认行为。
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            await LoadSpeechRecognizerAsync();

            ShowWizardWindow(WizardMode.Full);
            if (_configService.Current.NeedsInitialOnboarding)
            {
                AppLogger.Info("First-time setup was not completed, shutting down application.", "App");
                mainWindow.IsExplicitExit = true;
                mainWindow.Close();
                Shutdown();
                return;
            }
        }

        var savedDevices = _configService.Current.Devices
            .Where(d => d.BluetoothAddress != 0)
            .DistinctBy(d => d.BluetoothAddress)
            .ToArray();
        _bluetoothManager.SetAutoReconnectTargets(savedDevices.Select(d => d.BluetoothAddress));
        foreach (var device in savedDevices)
        {
            _bluetoothManager.SetDeviceVoiceSettings(device);
            if (!_bluetoothManager.IsDeviceReady(device.BluetoothAddress))
            {
                _ = _bluetoothManager.ConnectAsync(device.BluetoothAddress);
            }
        }

        // 上面那一次连接在开机冷启动时几乎必然失败：蓝牙栈刚上电、遥控器还在休眠。
        // 失败之后原来没有任何重试，于是按键和语音全都不通，要等用户自己去按遥控器
        // 或者把窗口打开才恢复。这里补一轮有界重试（1s → 60s，逐次退让）。
        _bluetoothManager.NotifyStartupReconnect();

        if (!showedInitialSetup && startupWizardMode is { } resumedMode)
            ShowWizardWindow(resumedMode);

        if (!startMinimized || (showedInitialSetup && _configService.Current.HasSkippedOnboarding))
        {
            mainWindow.Show();
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;
        _mainViewModel.ShowVoiceShortcutStartupNotice();
        AppLogger.Info("Application startup sequence completed successfully", "App");

        // 启动后后台悄悄问一次有没有新版本：有就把侧栏「关于」上的提示点亮。
        // 失败只在日志里留一句，不占用界面提示，也不挡启动。
        _ = _mainViewModel.AboutVm.CheckUpdateSilentlyAsync();

        // 界面已经交给用户了，语音模型在后台慢慢加载，就绪后再挂上去。
        _ = LoadSpeechRecognizerAsync();

        // 重装后蓝牙驱动的 ETW 参数是本次才补写的，驱动不会重读 ——
        // 不自动循环一次适配器，本次开机普通按键就全哑（只剩语音键）。
        _ = _mainViewModel.AutoCycleAdapterForFreshBthPortParamsAsync();
    }

    /// <summary>
    /// 后台加载本地语音识别模型，加载完成后挂到蓝牙管理器上并启用语音输入。
    ///
    /// 模型初始化要 3 秒左右，之前放在启动流程里同步执行，等于每次点图标都要
    /// 干等三秒。现在窗口先出来，用户能立刻看界面，语音输入稍后自动启用。
    /// </summary>
    /// <summary>
    /// 按配置里想要的状态，把开机自启对齐到系统真实状态。
    ///
    /// 只在启动时跑一次，而且放在后台：schtasks 一次要两三百毫秒，压在主线程上
    /// 会让窗口慢半拍。核对不上时必须如实归位（开关拨到真实的一面 + 一句原因），
    /// 不能让界面继续显示「已开启」而实际没有。
    /// </summary>
    private async Task ReconcileStartupRegistrationAsync()
    {
        bool desired = _configService?.Current.LaunchAtStartup ?? false;
        bool silentStartup = _configService?.Current.SilentStartup ?? true;

        bool ok;
        try
        {
            ok = await Task.Run(() => StartupService.EnsureLaunchAtStartup(desired, silentStartup));
        }
        catch (Exception ex)
        {
            AppLogger.Error($"开机自启核对抛异常（desired={desired}）", ex, "App");
            ok = false;
        }

        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                bool current = _configService?.Current.LaunchAtStartup ?? false;
                switch (DecideStartupReconcile(desired, current, ok))
                {
                    case StartupReconcileAction.IgnoreUserChanged:
                        // 核对期间用户动过开关：以他的动作为准，别拿启动时那份意图覆盖。
                        return;

                    case StartupReconcileAction.MarkCleanupDone:
                        _configService?.Update(cfg => cfg.StartupEntryCleanupDone = true);
                        return;

                    case StartupReconcileAction.ReportUnavailable:
                        _mainViewModel?.GeneralVm.ReportStartupRegistrationUnavailable(desired);
                        return;

                    default:
                        return;
                }
            });
        }
        catch (Exception ex)
        {
            AppLogger.Error($"开机自启核对结果回写界面失败：{ex.Message}", ex, "App");
        }
    }

    internal enum StartupReconcileAction
    {
        /// <summary>核对期间用户动过开关，不拿启动时那份意图覆盖。</summary>
        IgnoreUserChanged,
        /// <summary>系统状态与配置一致，无需回写。</summary>
        Confirmed,
        /// <summary>配置说关、系统里也确实清了，记下清理已完成。</summary>
        MarkCleanupDone,
        /// <summary>没对上，如实把开关拨到真实状态并给一句原因。</summary>
        ReportUnavailable,
    }

    /// <summary>
    /// 开机自启核对的回写决策（纯函数，单测直接喂数据）。
    ///
    /// 三条规则：
    /// 1. 核对期间用户改过开关 → 以用户的动作为准，什么都不做。
    /// 2. 核对成功：关着 → 记清理完成；开着 → 一致，不用动。
    /// 3. 核对失败 → 把真实状态告诉界面，别让开关继续说「开」。
    /// </summary>
    internal static StartupReconcileAction DecideStartupReconcile(bool desiredAtStartup, bool currentSetting, bool reconcileSucceeded)
    {
        if (currentSetting != desiredAtStartup) return StartupReconcileAction.IgnoreUserChanged;
        if (!reconcileSucceeded) return StartupReconcileAction.ReportUnavailable;
        return desiredAtStartup ? StartupReconcileAction.Confirmed : StartupReconcileAction.MarkCleanupDone;
    }

    /// <summary>
    /// 通知已在运行的主实例把窗口复原。
    /// 事件打不开不算错：本次本来就要退出，用户自己去托盘点开就行。
    /// </summary>
    internal static bool SignalExistingInstance(string eventName)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out var showEvent))
            {
                using (showEvent) showEvent.Set();
                return true;
            }
        }
        // 通知不到已有实例也无所谓：这次本来就要退出，用户自己去托盘点开就行。
        catch { }
        return false;
    }

    private async Task LoadSpeechRecognizerAsync()
    {
        // 首次运行会在开向导前先调一次，走到启动流程末尾又调一次。
        // 第二次必须什么都不做，否则会重新弹下载窗。
        if (_speechLoadStarted) return;
        _speechLoadStarted = true;

        try
        {
            if (!await EnsureSpeechModelAsync())
            {
                AppLogger.Warn("未启用本地语音输入：识别模型缺失", "App");
                return;
            }

            var recognizer = await Task.Run(TryCreateSpeechRecognizer);
            if (recognizer is null)
            {
                AppLogger.Warn("未启用本地语音输入：识别引擎不可用", "App");
                return;
            }

            var previous = _bluetoothManager?.AttachSpeechRecognizer(recognizer);
            DisposeRecognizerInBackground(previous);

            // 以前这里写死 true，等于「识别后自动回车」永远开着、用户关不掉。
            // 现在读配置，和通用页那个开关是同一个值。
            bool sendEnterAfterInsert = _configService?.Current.VoiceInput.SendEnterAfterInsert ?? true;
            if (_mainViewModel is not null && _mainViewModel.EnableLocalVoiceInput(sendEnterAfterInsert))
            {
                // 「启动后立刻说话没反应」到底有多久，就看这一行的时间差。
                AppLogger.Info(
                    $"本地语音输入已启用：识别 → 上屏{(sendEnterAfterInsert ? " → 回车" : "")}（语音可用，距进程启动 {ElapsedSinceStartupMs()}ms）",
                    "App");
            }
        }
        catch (Exception ex)
        {
            AppLogger.Error("语音识别引擎后台加载失败", ex, "App");
        }
    }

    /// <summary>
    /// 释放换下来的旧引擎。必须丢后台：旧引擎里挂着上百 MB 的模型，
    /// 而且在<strong>解码途中被释放</strong>正是之前两次原生崩溃的来源 ——
    /// 现在的 Dispose 会等这次解码跑完才真正释放句柄，等在 UI 线程上就是界面卡死。
    /// </summary>
    private static void DisposeRecognizerInBackground(
        RemoteBuddy.Platform.Windows.Audio.LocalSpeechRecognizer? recognizer)
    {
        if (recognizer is null) return;

        _ = Task.Run(() =>
        {
            try
            {
                recognizer.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"释放旧识别引擎失败：{ex.Message}", "App");
            }
        });
    }

    /// <summary>
    /// 识别引擎崩了之后的重建。崩过的原生句柄是废的，不换掉就会一直「没听清」——
    /// 这正是真机上「说完了却提示没听清、而音频指示灯还在动」的原因。
    ///
    /// 重建要读上百 MB 模型、约三秒，所以丢后台跑；同时只允许一个在跑，
    /// 失败之后冷却 30 秒再试 —— 偶发崩一次值得立刻重启，连着崩就说明另有原因，
    /// 每说一句重建一次只会把 CPU 全烧在这上面。
    /// </summary>
    private void OnSpeechRecognizerFaulted()
    {
        if (Interlocked.Exchange(ref _recognizerRebuilding, 1) == 1) return;

        _ = Task.Run(RebuildSpeechRecognizerOnce);
    }

    private void RebuildSpeechRecognizerOnce()
    {
        long retryDelayMs = -1;
        try
        {
            long now = Environment.TickCount64;
            long retryAfter = Volatile.Read(ref _recognizerRetryAfterMs);
            if (now < retryAfter)
            {
                AppLogger.Warn("识别引擎仍在冷却期，本次不重建", "App");
                retryDelayMs = DecideSpeechRecognizerRetryDelayMs(false, now, retryAfter);
                return;
            }

            AppLogger.Info("识别引擎已崩溃，开始后台重建", "App");
            var recognizer = TryCreateSpeechRecognizer();
            if (recognizer is null)
            {
                long cooldownUntil = Environment.TickCount64 + SpeechRecognizerRetryCooldownMs;
                Volatile.Write(ref _recognizerRetryAfterMs, cooldownUntil);
                AppLogger.Warn("识别引擎重建失败，30 秒后再试", "App");
                retryDelayMs = DecideSpeechRecognizerRetryDelayMs(false, Environment.TickCount64, cooldownUntil);
                return;
            }

            var previous = _bluetoothManager?.AttachSpeechRecognizer(recognizer);
            DisposeRecognizerInBackground(previous);

            // 换成功就把冷却清零，下一次崩了还能立刻救。
            Volatile.Write(ref _recognizerRetryAfterMs, 0);
            retryDelayMs = DecideSpeechRecognizerRetryDelayMs(true, Environment.TickCount64, 0);
            AppLogger.Info("识别引擎已重建，语音输入恢复", "App");
        }
        catch (Exception ex)
        {
            long cooldownUntil = Environment.TickCount64 + SpeechRecognizerRetryCooldownMs;
            Volatile.Write(ref _recognizerRetryAfterMs, cooldownUntil);
            AppLogger.Error("重建识别引擎失败", ex, "App");
            retryDelayMs = DecideSpeechRecognizerRetryDelayMs(false, Environment.TickCount64, cooldownUntil);
        }
        finally
        {
            Volatile.Write(ref _recognizerRebuilding, 0);
        }

        // 在清掉「正在重建」标记之后再排下一次唤醒，避免到点回调被自己的重入保护挡掉。
        if (retryDelayMs >= 0) ScheduleSpeechRecognizerRetry(retryDelayMs);
    }

    /// <summary>
    /// 重建尝试之后下一次自动重试要等多久（毫秒）；-1 表示不用再排。
    ///
    /// 规则：换成功就不用再排；失败或仍在冷却期，等到冷却截止时刻再试。
    /// 纯函数，单测直接喂数据。
    /// </summary>
    internal static long DecideSpeechRecognizerRetryDelayMs(bool rebuilt, long nowMs, long cooldownUntilMs) =>
        rebuilt ? -1 : Math.Max(0, cooldownUntilMs - nowMs);

    private void ScheduleSpeechRecognizerRetry(long delayMs)
    {
        if (Interlocked.Exchange(ref _recognizerRetryScheduled, 1) == 1)
        {
            AppLogger.Debug("识别引擎重试已在排队，不重复排", "App");
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _recognizerRetryCts.Token).ConfigureAwait(false);
                Volatile.Write(ref _recognizerRetryScheduled, 0);
                OnSpeechRecognizerFaulted();
            }
            catch (OperationCanceledException)
            {
                Volatile.Write(ref _recognizerRetryScheduled, 0);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref _recognizerRetryScheduled, 0);
                AppLogger.Error("识别引擎定时重试调度失败", ex, "App");
            }
        });
    }

    internal static WizardMode? GetStartupWizardMode(bool needsInitialSetup, WizardMode? draftMode) =>
        needsInitialSetup ? WizardMode.Full :
        draftMode is WizardMode.Full or WizardMode.Integration ? draftMode : null;

    private void ShowWizardWindow(WizardMode mode)
    {
        if (_configService == null || _bluetoothManager == null || _mainViewModel == null) return;

        AppLogger.Info($"Showing wizard dialog window: Mode={mode}", "App");
        var onboardingVm = new OnboardingViewModel(_configService, _bluetoothManager, mode);
        _mainViewModel.ActiveOnboardingVm = onboardingVm;

        var onboardingWin = new OnboardingWindow { DataContext = onboardingVm };
        if (MainWindow is { IsVisible: true })
        {
            onboardingWin.Owner = MainWindow;
        }

        onboardingVm.RequestClose += () => onboardingWin.Close();
        try
        {
            onboardingWin.ShowDialog();
            AppLogger.Info($"Wizard dialog closed. Mode={mode}, HasCompletedOnboarding={_configService.Current.HasCompletedOnboarding}", "App");
        }
        finally
        {
            onboardingVm.Dispose();
            _mainViewModel.ActiveOnboardingVm = null;
            _bluetoothManager.SetAutoReconnectTargets(_configService.Current.Devices.Select(d => d.BluetoothAddress));
            _mainViewModel.DevicesVm.Reload();
            _mainViewModel.MappingVm.LoadMappings();
            _mainViewModel.GeneralVm.RefreshState();
            _mainViewModel.UpdateVoiceKeyGuard();
        }
    }

    internal void ShowNewRemoteProbeWindow(Window? owner = null)
    {
        if (_mainViewModel == null) return;
        if (Windows.OfType<NewRemoteProbeWindow>().Any(w => w.IsVisible)) return;

        AppLogger.Info("Opening Detect New Remote probe wizard", "App");
        RunWithProbeSuspension(
            _mainViewModel,
            runProbe: () =>
            {
                WindowsNewRemoteProbeBackend? backend = null;
                NewRemoteProbeViewModel? probeVm = null;
                try
                {
                    backend = new WindowsNewRemoteProbeBackend();
                    probeVm = new NewRemoteProbeViewModel(
                        backend,
                        AboutViewModel.ResolveAppVersion(),
                        Environment.Is64BitProcess ? "x64" : "x86");
                    backend = null;

                    var probeWin = new NewRemoteProbeWindow { DataContext = probeVm };
                    var effectiveOwner = owner ?? (MainWindow is { IsVisible: true } ? MainWindow : null);
                    if (effectiveOwner != null)
                    {
                        probeWin.Owner = effectiveOwner;
                    }

                    probeVm.RequestClose += () => probeWin.Close();
                    probeWin.ShowDialog();
                }
                finally
                {
                    probeVm?.StopAll();
                    probeVm?.Dispose();
                    backend?.Dispose();
                }
            },
            resolveRestoreHwnd: () =>
            {
                nint restoreHwnd = 0;
                if (owner is { IsLoaded: true })
                {
                    restoreHwnd = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                }
                if (restoreHwnd == 0 && MainWindow != null)
                {
                    restoreHwnd = new System.Windows.Interop.WindowInteropHelper(MainWindow).Handle;
                }
                return restoreHwnd;
            });
    }

    internal static void RunWithProbeSuspension(
        MainViewModel mainViewModel,
        Action runProbe,
        Func<nint> resolveRestoreHwnd)
    {
        bool alreadySuspended = mainViewModel.IsNewRemoteProbeActive;
        bool didSuspend = false;
        try
        {
            if (!alreadySuspended)
            {
                didSuspend = true;
                mainViewModel.SuspendForNewRemoteProbe();
            }

            runProbe();
        }
        finally
        {
            if (didSuspend && mainViewModel.IsNewRemoteProbeActive)
            {
                nint restoreHwnd = 0;
                // 拿不到窗口句柄就按 0 处理（不复位到任何窗口），不该因此卡住恢复流程。
                try { restoreHwnd = resolveRestoreHwnd(); } catch { }
                mainViewModel.ResumeAfterNewRemoteProbe(restoreHwnd);
            }
        }
    }

    private void ReleaseKeysOnCrash() =>
        ReleaseHeldKeysSafely(
            NativeInputSender.ReleaseAllHeldSyntheticKeys,
            _mainViewModel is null ? null : _mainViewModel.ReleaseVoiceKeysOnCrash);

    /// <summary>
    /// 崩溃路径上把按住的键放掉。两边各自兜底：前一边抛了也要走后一边，
    /// 否则「合成键没松开」和「语音键没松开」会互相带走。
    /// 单测用 Actions 注入，验证的是「一侧抛异常另一侧照常执行」。
    /// </summary>
    internal static void ReleaseHeldKeysSafely(Action releaseSyntheticKeys, Action? releaseVoiceKeys)
    {
        try { releaseSyntheticKeys(); } catch { }
        try { releaseVoiceKeys?.Invoke(); } catch { /* 清理路径：失败可忽略 */ }
    }

    private void RunReleaseSmokeTest()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        RemoteBuddy.App.Resources.UiTheme.Apply(this);

        var failures = new List<string>();
        var size = new Size(1200, 800);

        // ① 先把每一种图标真画一遍 —— 这条是这条自检存在的理由。
        //    OnRender 里的代码只在渲染阶段跑，布局阶段完全不碰它，
        //    所以「一画就抛异常」的问题，布局对不上、测试对不上、打包也照常成功，
        //    一直要到用户双击程序才以闪退的形式爆出来（真的爆过一次）。
        failures.AddRange(RenderIconProbes());

        // ② 六个窗口各解析一遍 XAML、走一遍布局。
        //    不设 DataContext：绑定落空是静默的，但 XAML 解析、样式查找、
        //    资源键解析都会真跑，模板写错的窗口在这里就会抛。
        failures.AddRange(LayOutWindow("主窗口", () => new MainWindow(), size));
        failures.AddRange(LayOutWindow("首次引导", () => new OnboardingWindow(), size));
        failures.AddRange(LayOutWindow("检测遥控器", () => new NewRemoteProbeWindow(), size));
        failures.AddRange(LayOutWindow("操作反馈", () => new ActionFeedbackWindow(), size));
        failures.AddRange(LayOutWindow("语音浮层", () => new VoiceHudWindow(), size));
        failures.AddRange(LayOutWindow("场景词库与纠错", () => new SpeechLearningWindow(), size));
        failures.AddRange(LayOutWindow("下载模型", () => new ModelDownloadWindow(), size));
        RemoteBuddy.App.Resources.UiTheme.Apply(this, dark: true);
        failures.AddRange(LayOutWindow("深色场景词库与纠错", () => new SpeechLearningWindow(), size));
        failures.AddRange(LayOutWindow("深色主窗口", () => new MainWindow(), size));
        failures.AddRange(LayOutWindow("深色首次引导", () => new OnboardingWindow(), size));
        failures.AddRange(LayOutWindow("深色检测遥控器", () => new NewRemoteProbeWindow(), size));

        foreach (string failure in failures)
        {
            // 没有控制台可打（界面程序），日志也按设计不落盘，所以两条都留着：
            // 从命令行跑的时候能直接看见，退出码给脚本判定。
            Console.Error.WriteLine($"发布自检失败：{failure}");
            AppLogger.Error($"发布自检失败：{failure}", null, "App");
        }
        Console.Error.WriteLine($"发布自检完成：{failures.Count} 项失败");
        AppLogger.Info($"发布自检完成：{failures.Count} 项失败", "App");
        Shutdown(failures.Count == 0 ? 0 : 1);
    }

    /// <summary>
    /// 把每一种图标真的画进一张位图，确认既没抛异常、也不是一片空白。
    ///
    /// 画笔刻意用「不可冻结」的主题画刷：主题色是带 Color 绑定的 SolidColorBrush
    /// （切主题时就地变色），带绑定的 Freezable 的 CanFreeze 是 false。当初就是
    /// 因为绘制时无脑 Freeze 了它，真机双击直接闪退 —— 这里守的就是那一跤。
    /// </summary>
    private static List<string> RenderIconProbes()
    {
        var failures = new List<string>();

        System.Windows.Media.Brush? themeBrush = null;
        foreach (object? resource in System.Windows.Application.Current.Resources.Values)
        {
            if (resource is System.Windows.Media.SolidColorBrush { CanFreeze: false } brush)
            {
                themeBrush = brush;
                break;
            }
        }
        themeBrush ??= RemoteBuddy.App.Resources.UiTheme.Brush("#00CC66");

        const int side = 48;
        foreach (RemoteBuddy.App.Resources.IconKind kind in Enum.GetValues<RemoteBuddy.App.Resources.IconKind>())
        {
            if (kind == RemoteBuddy.App.Resources.IconKind.None) continue;

            try
            {
                // ⚠️ 不能拿 Window 当容器：窗口没 Show 之前视觉树根本没建起来，
                // 往 RenderTargetBitmap 里塞窗口内容什么都画不出来（子节点数都是 0），
                // 于是「画一遍」变成空转，自检永远是绿的。必须自己搭容器。
                var host = new System.Windows.Controls.Grid
                {
                    Width = side,
                    Height = side,
                    Background = System.Windows.Media.Brushes.Transparent
                };
                var icon = new RemoteBuddy.App.Resources.Icon
                {
                    Kind = kind,
                    Size = 32,
                    Foreground = themeBrush,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = System.Windows.VerticalAlignment.Center
                };
                host.Children.Add(icon);

                var bounds = new Size(side, side);
                host.Measure(bounds);
                host.Arrange(new Rect(bounds));
                host.UpdateLayout();

                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                    side, side, 96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(host);

                var pixels = new byte[side * side * 4];
                bitmap.CopyPixels(pixels, side * 4, 0);

                bool painted = false;
                for (int i = 3; i < pixels.Length; i += 4)
                {
                    // Pbgra32 是预乘格式，深色画出来 RGB 接近 0，只有透明度靠得住。
                    if (pixels[i] > 0) { painted = true; break; }
                }

                if (!painted)
                    failures.Add($"图标 {kind} 画出来是全空的（路径退化成空，或根本没进 OnRender）");
            }
            catch (Exception ex)
            {
                failures.Add($"图标 {kind} 绘制时抛异常：{ex.GetType().Name} {ex.Message}");
            }
        }

        return failures;
    }

    /// <summary>
    /// 构造一个窗口、解析它的 XAML、走一遍布局，然后关掉。
    ///
    /// 只 Measure/Arrange，不强行渲染 —— 窗口没 Show 时渲染这条路走不通
    /// （见上面 RenderIconProbes 里的说明）。窗口这一层要查的是「XAML 能不能
    /// 解析、模板和资源键能不能找到」，绘制层面的责任交给 RenderIconProbes。
    /// </summary>
    private static List<string> LayOutWindow(string name, Func<Window> factory, Size size)
    {
        Window? window = null;
        try
        {
            window = factory();
            window.ApplyTemplate();
            window.Measure(size);
            window.Arrange(new Rect(size));
            window.UpdateLayout();
            return [];
        }
        catch (Exception ex)
        {
            return [$"{name}解析/布局失败：{ex.GetType().Name} {ex.Message}"];
        }
        finally
        {
            try { window?.Close(); } catch { /* 清理路径：失败可忽略 */ }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info($"=== Application Exiting (ExitCode: {e.ApplicationExitCode}) ===", "App");
        _recognizerRetryCts.Cancel();
        _showWindowWait?.Unregister(null);
        _showWindowWait = null;
        _showWindowEvent?.Dispose();
        _showWindowEvent = null;
        _mainViewModel?.Dispose();
        _bluetoothManager?.Dispose();
        AppLogger.Flush();
        try { _instanceMutex?.ReleaseMutex(); } catch { /* 清理路径：失败可忽略 */ }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }

    internal static bool IsValidWorkerPipeName(string? pipeName)
    {
        const string prefix = "RemoteBuddy_ChromecastEtw_";
        if (string.IsNullOrWhiteSpace(pipeName) || !pipeName.StartsWith(prefix, StringComparison.Ordinal))
            return false;

        string suffix = pipeName[prefix.Length..];
        return suffix.Length == 32 && Guid.TryParseExact(suffix, "N", out _);
    }

    internal static bool TryRunChromecastWorker(string[] args, Action<string, int, EtwButtonSource[]>? workerRunner = null)
    {
        if (args.Length < 3 || args[0] != "--chromecast-worker") return false;

        string pipeName = args[1];
        if (!IsValidWorkerPipeName(pipeName))
        {
            AppLogger.Warn("Rejected ETW worker startup with invalid pipe name.", "App");
            return true;
        }
        int parentPid = 0;
        string encodedSources;
        if (args.Length >= 4 && int.TryParse(args[2], out int parsedPid))
        {
            parentPid = parsedPid;
            encodedSources = args[3];
        }
        else
        {
            encodedSources = args[2];
        }

        try
        {
            var sources = System.Text.Json.JsonSerializer.Deserialize<EtwButtonSource[]>(
                Convert.FromBase64String(encodedSources));
            if (sources != null)
            {
                if (workerRunner != null)
                    workerRunner(pipeName, parentPid, sources);
                else
                    ChromecastWorkerHost.RunWorker(pipeName, parentPid, sources);
            }
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            AppLogger.Warn("Invalid ETW worker arguments", "App");
        }
        return true;
    }
}
