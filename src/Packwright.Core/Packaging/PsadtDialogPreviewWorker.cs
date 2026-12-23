namespace Packwright.Core.Packaging;

/// <summary>
/// Out-of-process Windows PowerShell 5.1 (.NET Framework 4.7.2+ STA) worker script that loads a real
/// PSAppDeployToolkit 4.1 or 4.2 UI assembly set, instantiates its actual WPF Fluent dialogs offscreen
/// (cloaked via DWM so nothing flashes on screen or steals focus, and with all timers stopped so no
/// process is closed or reboot triggered), and returns PNG snapshots over UTF-8 JSON lines.
/// </summary>
internal static class PsadtDialogPreviewWorker
{
    internal const string ResponsePrefix = "PW_PREVIEW:";

    internal static readonly string Script = $$"""
param(
    [Parameter(Mandatory = $true)]
    [string]$ToolkitPath,
    [Parameter(Mandatory = $true)]
    [string]$Layout
)

$ErrorActionPreference = 'Stop'
[Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)
[Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)

Add-Type -AssemblyName PresentationFramework
Add-Type -AssemblyName PresentationCore
Add-Type -AssemblyName WindowsBase
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Web.Extensions

$csharp = @'
using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

public static class PackwrightPreviewWorker
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;
    private const int DWMWA_CLOAK = 13;
    private const double RenderDpi = 144.0;
    private const string Prefix = "{{ResponsePrefix}}";

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtr")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static void CloakWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
            int cloak = 1;
            DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
        }
        catch
        {
            // Best-effort cloaking; offscreen coordinates still hide the window.
        }
    }

    public static void Run(string toolkitPath, string layout)
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 };
        string libDir = string.Equals(layout, "V42", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(toolkitPath, "PSAppDeployToolkit", "lib", "net472")
            : Path.Combine(toolkitPath, "PSAppDeployToolkit", "lib");

        var resolving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
        {
            string simpleName;
            try { simpleName = new AssemblyName(args.Name).Name; }
            catch { return null; }
            if (string.IsNullOrEmpty(simpleName) || simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
                return null;
            if (!resolving.Add(simpleName))
                return null;
            try
            {
                string candidate = Path.Combine(libDir, simpleName + ".dll");
                return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
            }
            catch
            {
                return null;
            }
            finally
            {
                resolving.Remove(simpleName);
            }
        };

        Engine engine;
        try
        {
            engine = new Engine(toolkitPath, libDir, string.Equals(layout, "V42", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            WriteJson(serializer, new Dictionary<string, object> { { "ready", false }, { "error", ex.ToString() } });
            return;
        }

        Application app = Application.Current;
        if (app == null)
        {
            app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        }
        engine.InitializeApplication(app);

        WriteJson(serializer, new Dictionary<string, object> { { "ready", true }, { "layout", layout } });

        var readerThread = new Thread(() =>
        {
            try
            {
                string line;
                while ((line = Console.In.ReadLine()) != null)
                {
                    line = line.TrimStart('\uFEFF');
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    Dictionary<string, object> request;
                    try
                    {
                        request = serializer.Deserialize<Dictionary<string, object>>(line);
                    }
                    catch (Exception ex)
                    {
                        WriteJson(serializer, new Dictionary<string, object> { { "error", "Invalid JSON: " + ex.Message } });
                        continue;
                    }

                    if (request == null) continue;
                    object cmdObj;
                    if (request.TryGetValue("cmd", out cmdObj) && string.Equals(Convert.ToString(cmdObj), "exit", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    Dictionary<string, object> response = null;
                    try
                    {
                        response = app.Dispatcher.Invoke(() => engine.RenderBatch(request));
                    }
                    catch (Exception ex)
                    {
                        response = new Dictionary<string, object> { { "error", UnwrapException(ex).Message } };
                    }
                    object reqId;
                    if (request.TryGetValue("id", out reqId) && reqId != null)
                    {
                        response["id"] = reqId;
                    }
                    WriteJson(serializer, response);
                }
            }
            catch
            {
                // Stdin closed or host exited.
            }
            finally
            {
                try { app.Dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); } catch { }
            }
        })
        {
            IsBackground = true,
            Name = "PackwrightPreviewStdinReader",
        };
        readerThread.Start();

        app.Run();
    }

    private static void WriteJson(JavaScriptSerializer serializer, Dictionary<string, object> payload)
    {
        Console.Out.WriteLine(Prefix + serializer.Serialize(payload));
        Console.Out.Flush();
    }

    private static Exception UnwrapException(Exception ex)
    {
        while (ex is TargetInvocationException && ex.InnerException != null)
        {
            ex = ex.InnerException;
        }
        return ex;
    }

    private sealed class Engine
    {
        private readonly bool _isV42;
        private readonly Assembly _uiAsm;
        private readonly Assembly _dialogAsm;
        private readonly Assembly _themeAsm;

        private readonly Type _fluentBaseType;
        private readonly Type _closeAppsDialogType;
        private readonly Type _progressDialogType;
        private readonly Type _customDialogType;
        private readonly Type _restartDialogType;

        private readonly Type _closeAppsOptionsType;
        private readonly Type _progressOptionsType;
        private readonly Type _customOptionsType;
        private readonly Type _restartOptionsType;
        private readonly Type _closeAppsStringsType;
        private readonly Type _restartStringsType;
        private readonly Type _closeAppsStateType;
        private readonly Type _deploymentTypeEnum;
        private readonly Type _appToCloseType;

        private readonly FieldInfo _canCloseField;
        private readonly FieldInfo _countdownTimerField;
        private readonly FieldInfo _expiryTimerField;
        private readonly FieldInfo _persistTimerField;
        private readonly FieldInfo _countdownStopwatchField;
        private readonly MethodInfo _setDialogIconMethod;
        private readonly MethodInfo _setDialogAccentMethod;
        private readonly MethodInfo _updateCountdownDisplayMethod;
        private readonly PropertyInfo _appsToCloseProp;
        private readonly MethodInfo _appsCollectionChangedMethod;

        private readonly Type _themeManagerType;
        private readonly Type _accentManagerType;
        private readonly Type _appThemeEnum;
        private readonly Type _backdropEnum;
        private readonly Type _elemThemeEnum;
        private readonly MethodInfo _fluenceApplyMethod;
        private readonly MethodInfo _fluenceGetResolvedThemeMethod;
        private readonly PropertyInfo _fluenceCurrentBackdropProp;
        private readonly MethodInfo _fluenceApplySystemAccentMethod;
        private readonly PropertyInfo _inkoreCurrentProp;
        private readonly PropertyInfo _inkoreAppThemeProp;
        private readonly PropertyInfo _inkoreAccentColorProp;
        private readonly MethodInfo _inkoreSetRequestedThemeMethod;

        private readonly BitmapSource _genericAppIcon;
        private string _appliedTheme = null;

        private const BindingFlags AllInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        private const BindingFlags AllStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        public Engine(string toolkitPath, string libDir, bool isV42)
        {
            _isV42 = isV42;
            _uiAsm = Assembly.LoadFrom(Path.Combine(libDir, "PSADT.UserInterface.dll"));

            if (_isV42)
            {
                _dialogAsm = Assembly.LoadFrom(Path.Combine(libDir, "PSADT.UserInterface.Interfaces.dll"));
                _themeAsm = Assembly.LoadFrom(Path.Combine(libDir, "Fluence.Wpf.dll"));
                Assembly.LoadFrom(Path.Combine(libDir, "PSAppDeployToolkit.dll"));

                _fluentBaseType = RequireType(_dialogAsm, "PSADT.UserInterface.Interfaces.Fluent.FluentDialog");
                _closeAppsDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Interfaces.Fluent.CloseAppsDialog");
                _progressDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Interfaces.Fluent.ProgressDialog");
                _customDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Interfaces.Fluent.CustomDialog");
                _restartDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Interfaces.Fluent.RestartDialog");
                _appToCloseType = RequireType(_dialogAsm, "PSADT.UserInterface.Interfaces.Fluent.CloseAppsDialog+AppToClose");

                _themeManagerType = RequireType(_themeAsm, "Fluence.Wpf.ApplicationThemeManager");
                _accentManagerType = _themeAsm.GetType("Fluence.Wpf.ApplicationAccentColorManager", throwOnError: false);
                _appThemeEnum = RequireType(_themeAsm, "Fluence.Wpf.ApplicationTheme");
                _backdropEnum = RequireType(_themeAsm, "Fluence.Wpf.WindowBackdropType");
                _fluenceApplyMethod = _themeManagerType.GetMethod("Apply", AllStatic, null, new[] { _appThemeEnum, _backdropEnum }, null);
                _fluenceGetResolvedThemeMethod = _themeManagerType.GetMethod("GetResolvedTheme", AllStatic, null, Type.EmptyTypes, null);
                _fluenceCurrentBackdropProp = _themeManagerType.GetProperty("CurrentBackdrop", AllStatic);
                _fluenceApplySystemAccentMethod = _accentManagerType != null
                    ? _accentManagerType.GetMethod("ApplySystemAccent", AllStatic, null, Type.EmptyTypes, null)
                    : null;
            }
            else
            {
                _dialogAsm = _uiAsm;
                _themeAsm = Assembly.LoadFrom(Path.Combine(libDir, "iNKORE.UI.WPF.Modern.dll"));
                string controlsDll = Path.Combine(libDir, "iNKORE.UI.WPF.Modern.Controls.dll");
                if (File.Exists(controlsDll)) Assembly.LoadFrom(controlsDll);
                string psadtDll = Path.Combine(libDir, "PSADT.dll");
                if (File.Exists(psadtDll)) Assembly.LoadFrom(psadtDll);

                _fluentBaseType = RequireType(_dialogAsm, "PSADT.UserInterface.Dialogs.Fluent.FluentDialog");
                _closeAppsDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Dialogs.Fluent.CloseAppsDialog");
                _progressDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Dialogs.Fluent.ProgressDialog");
                _customDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Dialogs.Fluent.CustomDialog");
                _restartDialogType = RequireType(_dialogAsm, "PSADT.UserInterface.Dialogs.Fluent.RestartDialog");
                _appToCloseType = RequireType(_dialogAsm, "PSADT.UserInterface.Dialogs.Fluent.CloseAppsDialog+AppToClose");

                _themeManagerType = RequireType(_themeAsm, "iNKORE.UI.WPF.Modern.ThemeManager");
                _appThemeEnum = RequireType(_themeAsm, "iNKORE.UI.WPF.Modern.ApplicationTheme");
                _elemThemeEnum = RequireType(_themeAsm, "iNKORE.UI.WPF.Modern.ElementTheme");
                _inkoreCurrentProp = _themeManagerType.GetProperty("Current", AllStatic);
                _inkoreAppThemeProp = _themeManagerType.GetProperty("ApplicationTheme", AllInstance);
                _inkoreAccentColorProp = _themeManagerType.GetProperty("AccentColor", AllInstance);
                _inkoreSetRequestedThemeMethod = _themeManagerType.GetMethod("SetRequestedTheme", AllStatic);
            }

            _closeAppsOptionsType = RequireType(_uiAsm, "PSADT.UserInterface.DialogOptions.CloseAppsDialogOptions");
            _progressOptionsType = RequireType(_uiAsm, "PSADT.UserInterface.DialogOptions.ProgressDialogOptions");
            _customOptionsType = RequireType(_uiAsm, "PSADT.UserInterface.DialogOptions.CustomDialogOptions");
            _restartOptionsType = RequireType(_uiAsm, "PSADT.UserInterface.DialogOptions.RestartDialogOptions");
            _closeAppsStringsType = RequireType(_uiAsm, "PSADT.UserInterface.DialogOptions.CloseAppsDialogOptions+CloseAppsDialogStrings");
            _restartStringsType = RequireType(_uiAsm, "PSADT.UserInterface.DialogOptions.RestartDialogOptions+RestartDialogStrings");
            _closeAppsStateType = RequireType(_uiAsm, "PSADT.UserInterface.DialogState.CloseAppsDialogState");

            ConstructorInfo depCtor = _closeAppsOptionsType.GetConstructors(AllInstance)
                .FirstOrDefault(c => c.GetParameters().Length == 2);
            if (depCtor == null) throw new InvalidOperationException("Unable to locate DeploymentType parameter on CloseAppsDialogOptions.");
            _deploymentTypeEnum = depCtor.GetParameters()[0].ParameterType;

            _canCloseField = _fluentBaseType.GetField("_canClose", AllInstance);
            _countdownTimerField = _fluentBaseType.GetField("_countdownTimer", AllInstance);
            _expiryTimerField = _fluentBaseType.GetField("_expiryTimer", AllInstance);
            _persistTimerField = _fluentBaseType.GetField("_persistTimer", AllInstance);
            _countdownStopwatchField = _fluentBaseType.GetField("_countdownStopwatch", AllInstance);
            _setDialogIconMethod = _fluentBaseType.GetMethod("SetDialogIcon", AllInstance);
            _setDialogAccentMethod = _fluentBaseType.GetMethod("SetDialogAccent", AllInstance);
            _updateCountdownDisplayMethod = _fluentBaseType.GetMethod("UpdateCountdownDisplay", AllInstance);
            _appsToCloseProp = _closeAppsDialogType.GetProperty("AppsToCloseCollection", AllInstance);
            _appsCollectionChangedMethod = _closeAppsDialogType.GetMethod("AppsToCloseCollection_CollectionChanged", AllInstance);

            _genericAppIcon = Imaging.CreateBitmapSourceFromHIcon(
                SystemIcons.Application.Handle,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            _genericAppIcon.Freeze();
        }

        public void InitializeApplication(Application app)
        {
            if (!_isV42)
            {
                Type themeRes = _themeAsm.GetType("iNKORE.UI.WPF.Modern.ThemeResources");
                if (themeRes != null)
                {
                    var dict = Activator.CreateInstance(themeRes) as ResourceDictionary;
                    if (dict != null) app.Resources.MergedDictionaries.Add(dict);
                }

                Type ctrlRes = _themeAsm.GetType("iNKORE.UI.WPF.Modern.Controls.XamlControlsResources");
                if (ctrlRes != null)
                {
                    var dict = Activator.CreateInstance(ctrlRes) as ResourceDictionary;
                    if (dict != null) app.Resources.MergedDictionaries.Add(dict);
                }
            }
        }

        public Dictionary<string, object> RenderBatch(Dictionary<string, object> request)
        {
            bool darkMode = GetBool(request, "darkMode");
            string themeName = darkMode ? "Dark" : "Light";
            EnsureTheme(themeName);

            int? accentColor = GetNullableInt(request, "accentColor");
            int? darkAccentColor = GetNullableInt(request, "darkAccentColor");
            ResetSystemAccentIfNeeded(darkMode ? (darkAccentColor ?? accentColor) : accentColor);

            string depTypeStr = GetString(request, "deploymentType") ?? "Install";
            object deploymentType = Enum.Parse(_deploymentTypeEnum, depTypeStr, ignoreCase: true);

            string langName = GetString(request, "language");
            CultureInfo culture = ResolveCulture(langName);

            var baseArgs = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                { "appTitle", GetString(request, "appTitle") ?? "Application" },
                { "subtitle", GetString(request, "subtitle") ?? "" },
                { "appIconImage", GetString(request, "appIconPath") ?? "" },
                { "appIconDarkImage", GetString(request, "appDarkIconPath") ?? GetString(request, "appIconPath") ?? "" },
                { "appBannerImage", GetString(request, "appBannerPath") ?? "" },
                { "appTaskbarIconImage", GetString(request, "appTaskbarIconPath") ?? GetString(request, "appIconPath") ?? "" },
                { "dialogTopMost", false },
                { "language", culture },
                { "fluentAccentColor", GetNullableInt(request, "accentColor") },
                { "fluentAccentColorDark", GetNullableInt(request, "darkAccentColor") },
                { "dialogAllowMove", false },
                { "dialogAllowMinimize", false },
            };

            var result = new Dictionary<string, object>();
            var errors = new List<string>();

            var welcomeSpec = GetDict(request, "welcome");
            if (welcomeSpec != null)
            {
                try { result["welcome"] = RenderWelcome(baseArgs, deploymentType, welcomeSpec, themeName); }
                catch (Exception ex) { errors.Add("welcome: " + UnwrapException(ex).Message); }
            }

            var progressSpec = GetDict(request, "progress");
            if (progressSpec != null)
            {
                try { result["progress"] = RenderProgress(baseArgs, progressSpec, themeName); }
                catch (Exception ex) { errors.Add("progress: " + UnwrapException(ex).Message); }
            }

            var completionSpec = GetDict(request, "completion");
            if (completionSpec != null)
            {
                try { result["completion"] = RenderCompletion(baseArgs, completionSpec, themeName); }
                catch (Exception ex) { errors.Add("completion: " + UnwrapException(ex).Message); }
            }

            var restartSpec = GetDict(request, "restart");
            if (restartSpec != null)
            {
                try { result["restart"] = RenderRestart(baseArgs, deploymentType, restartSpec, themeName); }
                catch (Exception ex) { errors.Add("restart: " + UnwrapException(ex).Message); }
            }

            if (errors.Count > 0)
            {
                result["error"] = string.Join("; ", errors);
            }

            return result;
        }

        private string RenderWelcome(Dictionary<string, object> baseArgs, object deploymentType, Dictionary<string, object> spec, string themeName)
        {
            var args = new Dictionary<string, object>(baseArgs, StringComparer.OrdinalIgnoreCase);
            args["dialogAllowMinimize"] = GetBool(spec, "allowMinimize");
            args["hideCloseButton"] = GetBool(spec, "hideCloseButton");
            args["forcedCountdown"] = GetBool(spec, "forcedCountdown");
            args["unlimitedDeferrals"] = GetBool(spec, "unlimitedDeferrals");
            args["continueOnProcessClosure"] = false;

            int? deferTimes = GetNullableInt(spec, "deferralsRemaining");
            if (deferTimes.HasValue && deferTimes.Value > 0)
            {
                args["deferralsRemaining"] = (uint)deferTimes.Value;
            }

            string deadlineIso = GetString(spec, "deferralDeadline");
            DateTime parsedDeadline;
            if (!string.IsNullOrWhiteSpace(deadlineIso) && DateTime.TryParse(deadlineIso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out parsedDeadline))
            {
                args["deferralDeadline"] = parsedDeadline;
            }

            int? countdownSec = GetNullableInt(spec, "countdownSeconds");
            if (countdownSec.HasValue && countdownSec.Value > 0)
            {
                args["countdownDuration"] = TimeSpan.FromSeconds(countdownSec.Value);
            }

            string customMsg = GetString(spec, "customMessage");
            if (!string.IsNullOrWhiteSpace(customMsg))
            {
                args["customMessageText"] = customMsg;
            }

            var stringsDict = GetDict(spec, "strings");
            args["strings"] = BuildStringsObject(_closeAppsStringsType, stringsDict, deploymentType);

            object options = InvokeNamedConstructor(_closeAppsOptionsType, args);
            object state = FormatterServices.GetUninitializedObject(_closeAppsStateType);

            ConstructorInfo dlgCtor = _closeAppsDialogType.GetConstructors(AllInstance)
                .FirstOrDefault(c => c.GetParameters().Length == 2);
            if (dlgCtor == null) throw new InvalidOperationException("CloseAppsDialog constructor not found.");

            var dialog = (Window)dlgCtor.Invoke(new[] { options, state });
            StopAllTimers(dialog);

            var processes = GetDictList(spec, "processes");
            return RenderDialogToBase64Png(dialog, themeName, () =>
            {
                StopAllTimers(dialog);
                if (processes.Count > 0 && _appsToCloseProp != null)
                {
                    var appsCol = _appsToCloseProp.GetValue(dialog) as IList;
                    if (appsCol != null)
                    {
                        var nameField = _appToCloseType.GetField("<Name>k__BackingField", AllInstance);
                        var descField = _appToCloseType.GetField("<Description>k__BackingField", AllInstance);
                        var iconField = _appToCloseType.GetField("<Icon>k__BackingField", AllInstance);
                        foreach (var proc in processes)
                        {
                            string pName = GetString(proc, "name") ?? "";
                            string pDesc = GetString(proc, "description");
                            if (string.IsNullOrWhiteSpace(pDesc)) pDesc = pName;
                            object item = FormatterServices.GetUninitializedObject(_appToCloseType);
                            if (nameField != null) nameField.SetValue(item, pName);
                            if (descField != null) descField.SetValue(item, pDesc);
                            if (iconField != null) iconField.SetValue(item, _genericAppIcon);
                            appsCol.Add(item);
                        }

                        if (_appsCollectionChangedMethod != null)
                        {
                            var resetArgs = new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset);
                            _appsCollectionChangedMethod.Invoke(dialog, new object[] { appsCol, resetArgs });
                            dialog.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
                        }
                    }
                }
            });
        }

        private string RenderProgress(Dictionary<string, object> baseArgs, Dictionary<string, object> spec, string themeName)
        {
            var args = new Dictionary<string, object>(baseArgs, StringComparer.OrdinalIgnoreCase);
            args["progressMessageText"] = GetString(spec, "statusMessage") ?? "Installing…";
            args["progressDetailMessageText"] = GetString(spec, "statusMessageDetail") ?? "";
            double? pct = GetNullableDouble(spec, "progressPercent");
            if (pct.HasValue)
            {
                args["progressPercentage"] = pct.Value;
            }

            object options = InvokeNamedConstructor(_progressOptionsType, args);
            ConstructorInfo dlgCtor = _progressDialogType.GetConstructors(AllInstance)
                .FirstOrDefault(c => c.GetParameters().Length == 1);
            if (dlgCtor == null) throw new InvalidOperationException("ProgressDialog constructor not found.");

            var dialog = (Window)dlgCtor.Invoke(new[] { options });
            StopAllTimers(dialog);
            return RenderDialogToBase64Png(dialog, themeName, () => StopAllTimers(dialog));
        }

        private string RenderCompletion(Dictionary<string, object> baseArgs, Dictionary<string, object> spec, string themeName)
        {
            var args = new Dictionary<string, object>(baseArgs, StringComparer.OrdinalIgnoreCase);
            args["messageText"] = GetString(spec, "message") ?? "";
            args["buttonRightText"] = GetString(spec, "buttonText") ?? "OK";
            args["minimizeWindows"] = false;

            object options = InvokeNamedConstructor(_customOptionsType, args);
            ConstructorInfo dlgCtor = _customDialogType.GetConstructors(AllInstance)
                .FirstOrDefault(c => c.GetParameters().Length == 1 && c.GetParameters()[0].ParameterType == _customOptionsType);
            Window dialog;
            if (dlgCtor != null)
            {
                dialog = (Window)dlgCtor.Invoke(new[] { options });
            }
            else
            {
                dlgCtor = _customDialogType.GetConstructors(AllInstance)
                    .FirstOrDefault(c => c.GetParameters().Length == 2
                        && c.GetParameters()[0].ParameterType == _customOptionsType
                        && c.GetParameters()[1].ParameterType == typeof(bool));
                if (dlgCtor == null) throw new InvalidOperationException("CustomDialog constructor not found.");
                dialog = (Window)dlgCtor.Invoke(new object[] { options, false });
            }
            StopAllTimers(dialog);
            return RenderDialogToBase64Png(dialog, themeName, () => StopAllTimers(dialog));
        }

        private string RenderRestart(Dictionary<string, object> baseArgs, object deploymentType, Dictionary<string, object> spec, string themeName)
        {
            var args = new Dictionary<string, object>(baseArgs, StringComparer.OrdinalIgnoreCase);
            bool noCountdown = GetBool(spec, "noCountdown");
            if (!noCountdown)
            {
                int seconds = GetNullableInt(spec, "countdownSeconds") ?? 60;
                if (seconds <= 0) seconds = 60;
                int noHide = GetNullableInt(spec, "countdownNoHideSeconds") ?? Math.Min(60, seconds);
                if (noHide < 0) noHide = 0;
                if (noHide > seconds) noHide = seconds;
                args["countdownDuration"] = TimeSpan.FromSeconds(seconds);
                if (noHide > 0)
                {
                    args["countdownNoMinimizeDuration"] = TimeSpan.FromSeconds(noHide);
                }
            }

            args["dialogAllowCancel"] = GetBool(spec, "allowCancel");
            args["noForceCloseApps"] = GetBool(spec, "noForceCloseApps");
            string reason = GetString(spec, "shutdownReasonText");
            if (!string.IsNullOrWhiteSpace(reason))
            {
                args["shutdownReasonText"] = reason;
            }

            var stringsDict = GetDict(spec, "strings");
            args["strings"] = BuildStringsObject(_restartStringsType, stringsDict, deploymentType);

            object options = InvokeNamedConstructor(_restartOptionsType, args);
            ConstructorInfo dlgCtor = _restartDialogType.GetConstructors(AllInstance)
                .FirstOrDefault(c => c.GetParameters().Length == 1);
            if (dlgCtor == null) throw new InvalidOperationException("RestartDialog constructor not found.");

            var dialog = (Window)dlgCtor.Invoke(new[] { options });
            // CRITICAL: Stop countdown timer immediately so RestartDialog can NEVER initiate a restart.
            StopAllTimers(dialog);
            return RenderDialogToBase64Png(dialog, themeName, () => StopAllTimers(dialog));
        }

        private void ResetSystemAccentIfNeeded(int? effectiveAccent)
        {
            if (effectiveAccent.HasValue) return;
            try
            {
                if (_isV42)
                {
                    if (_fluenceApplySystemAccentMethod != null)
                    {
                        _fluenceApplySystemAccentMethod.Invoke(null, null);
                    }
                }
                else if (_inkoreCurrentProp != null && _inkoreAccentColorProp != null)
                {
                    object currentMgr = _inkoreCurrentProp.GetValue(null);
                    _inkoreAccentColorProp.SetValue(currentMgr, null);
                }
            }
            catch
            {
            }
        }

        private void EnsureTheme(string themeName)
        {
            object appTheme = Enum.Parse(_appThemeEnum, themeName, ignoreCase: true);
            if (_isV42)
            {
                if (_fluenceApplyMethod != null)
                {
                    object backdropNone = Enum.Parse(_backdropEnum, "None", ignoreCase: true);
                    bool alreadyMatches = false;
                    if (_fluenceGetResolvedThemeMethod != null && _fluenceCurrentBackdropProp != null)
                    {
                        object resolved = _fluenceGetResolvedThemeMethod.Invoke(null, null);
                        object backdrop = _fluenceCurrentBackdropProp.GetValue(null);
                        alreadyMatches = Equals(resolved, appTheme) && Equals(backdrop, backdropNone);
                    }

                    if (!alreadyMatches)
                    {
                        _fluenceApplyMethod.Invoke(null, new[] { appTheme, backdropNone });
                    }
                }
            }
            else
            {
                object currentMgr = _inkoreCurrentProp.GetValue(null);
                object currentTheme = _inkoreAppThemeProp.GetValue(currentMgr);
                if (!Equals(currentTheme, appTheme))
                {
                    _inkoreAppThemeProp.SetValue(currentMgr, appTheme);
                }
            }

            _appliedTheme = themeName;
        }

        private void ApplyThemeToDialog(Window dialog, string themeName)
        {
            EnsureTheme(themeName);
            object appTheme = Enum.Parse(_appThemeEnum, themeName, ignoreCase: true);
            if (_isV42)
            {
                if (_setDialogIconMethod != null) _setDialogIconMethod.Invoke(dialog, new[] { appTheme });
                if (_setDialogAccentMethod != null) _setDialogAccentMethod.Invoke(dialog, new[] { appTheme });
            }
            else
            {
                object elemTheme = Enum.Parse(_elemThemeEnum, themeName, ignoreCase: true);
                if (_inkoreSetRequestedThemeMethod != null) _inkoreSetRequestedThemeMethod.Invoke(null, new object[] { dialog, elemTheme });
                if (_setDialogIconMethod != null) _setDialogIconMethod.Invoke(dialog, null);
            }
        }

        private string RenderDialogToBase64Png(Window dialog, string themeName, Action beforeCapture)
        {
            ApplyThemeToDialog(dialog, themeName);

            bool isDark = string.Equals(themeName, "Dark", StringComparison.OrdinalIgnoreCase);
            var bgColor = isDark
                ? System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20)
                : System.Windows.Media.Color.FromRgb(0xF3, 0xF3, 0xF3);
            var bgBrush = new SolidColorBrush(bgColor);
            bgBrush.Freeze();

            if (_isV42)
            {
                dialog.Background = bgBrush;
            }

            dialog.ShowInTaskbar = false;
            dialog.ShowActivated = false;
            dialog.Topmost = false;
            dialog.WindowStartupLocation = WindowStartupLocation.Manual;
            dialog.Left = -32000;
            dialog.Top = -32000;

            dialog.SourceInitialized += (s, e) =>
            {
                var w = (Window)s;
                CloakWindow(new WindowInteropHelper(w).Handle);
            };

            string base64 = null;
            Exception captureError = null;
            var frame = new DispatcherFrame();

            dialog.ContentRendered += (s, e) =>
            {
                var w = (Window)s;
                try
                {
                    if (beforeCapture != null) beforeCapture();
                    w.Left = -32000;
                    w.Top = -32000;
                    w.UpdateLayout();

                    double widthDip = Math.Max(1.0, w.ActualWidth);
                    double heightDip = Math.Max(1.0, w.ActualHeight);
                    double scale = RenderDpi / 96.0;
                    int pxW = Math.Max(1, (int)Math.Ceiling(widthDip * scale));
                    int pxH = Math.Max(1, (int)Math.Ceiling(heightDip * scale));

                    var dv = new DrawingVisual();
                    using (var dc = dv.RenderOpen())
                    {
                        var rect = new Rect(0, 0, widthDip, heightDip);
                        dc.DrawRectangle(bgBrush, null, rect);
                        dc.DrawRectangle(new VisualBrush(w), null, rect);
                    }

                    var rtb = new RenderTargetBitmap(pxW, pxH, RenderDpi, RenderDpi, PixelFormats.Pbgra32);
                    rtb.Render(dv);

                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    using (var ms = new MemoryStream())
                    {
                        encoder.Save(ms);
                        base64 = Convert.ToBase64String(ms.ToArray());
                    }
                }
                catch (Exception ex)
                {
                    captureError = ex;
                }
                finally
                {
                    ForceClose(w);
                    frame.Continue = false;
                }
            };

            var safetyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            safetyTimer.Tick += (s, e) =>
            {
                safetyTimer.Stop();
                captureError = new TimeoutException("Timed out rendering dialog.");
                ForceClose(dialog);
                frame.Continue = false;
            };
            dialog.Closed += (s, e) =>
            {
                frame.Continue = false;
            };
            safetyTimer.Start();

            try
            {
                dialog.Show();
                Dispatcher.PushFrame(frame);
            }
            finally
            {
                safetyTimer.Stop();
                ForceClose(dialog);
                var disposable = dialog as IDisposable;
                if (disposable != null)
                {
                    try { disposable.Dispose(); } catch { }
                }
            }

            if (captureError != null) throw captureError;
            if (base64 == null) throw new InvalidOperationException("Dialog closed before rendering completed.");
            return base64;
        }

        private void StopAllTimers(Window dialog)
        {
            StopTimerField(dialog, _countdownTimerField);
            StopTimerField(dialog, _expiryTimerField);
            StopTimerField(dialog, _persistTimerField);
            if (_countdownStopwatchField != null)
            {
                var sw = _countdownStopwatchField.GetValue(dialog) as Stopwatch;
                if (sw != null) sw.Reset();
            }
            if (_updateCountdownDisplayMethod != null)
            {
                try { _updateCountdownDisplayMethod.Invoke(dialog, null); } catch { }
            }
        }

        private static void StopTimerField(object target, FieldInfo field)
        {
            if (field == null) return;
            var timer = field.GetValue(target) as DispatcherTimer;
            if (timer != null) timer.Stop();
        }

        private void ForceClose(Window dialog)
        {
            try
            {
                StopAllTimers(dialog);
                if (_canCloseField != null) _canCloseField.SetValue(dialog, true);
                if (dialog.IsLoaded || dialog.IsVisible)
                {
                    dialog.Close();
                }
            }
            catch
            {
            }
        }

        private object BuildStringsObject(Type stringsType, Dictionary<string, object> data, object deploymentType)
        {
            Hashtable table = ToCaseInsensitiveHashtable(data);
            ConstructorInfo ctor = stringsType.GetConstructors(AllInstance)
                .FirstOrDefault(c =>
                {
                    var ps = c.GetParameters();
                    return ps.Length == 2 && typeof(IDictionary).IsAssignableFrom(ps[0].ParameterType);
                });
            if (ctor == null) throw new InvalidOperationException("Strings constructor not found on " + stringsType.FullName);
            return ctor.Invoke(new object[] { table, deploymentType });
        }

        private static Hashtable ToCaseInsensitiveHashtable(Dictionary<string, object> dict)
        {
            var ht = new Hashtable(StringComparer.OrdinalIgnoreCase);
            if (dict == null) return ht;
            foreach (var kv in dict)
            {
                var child = kv.Value as Dictionary<string, object>;
                if (child != null)
                {
                    ht[kv.Key] = ToCaseInsensitiveHashtable(child);
                }
                else
                {
                    ht[kv.Key] = kv.Value;
                }
            }
            return ht;
        }

        private static object InvokeNamedConstructor(Type type, Dictionary<string, object> values)
        {
            ConstructorInfo ctor = type.GetConstructors(AllInstance)
                .OrderByDescending(c => c.GetParameters().Length)
                .FirstOrDefault();
            if (ctor == null) throw new InvalidOperationException("No constructor found for " + type.FullName);

            ParameterInfo[] parameters = ctor.GetParameters();
            var args = new object[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                ParameterInfo p = parameters[i];
                object raw;
                if (values.TryGetValue(p.Name, out raw))
                {
                    args[i] = ConvertArg(raw, p.ParameterType);
                }
                else if (p.HasDefaultValue)
                {
                    args[i] = p.DefaultValue;
                }
                else if (p.ParameterType.IsValueType && Nullable.GetUnderlyingType(p.ParameterType) == null)
                {
                    args[i] = Activator.CreateInstance(p.ParameterType);
                }
                else
                {
                    args[i] = null;
                }
            }
            return ctor.Invoke(args);
        }

        private static object ConvertArg(object raw, Type targetType)
        {
            if (raw == null)
            {
                return targetType.IsValueType && Nullable.GetUnderlyingType(targetType) == null
                    ? Activator.CreateInstance(targetType)
                    : null;
            }

            Type underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
            if (underlying.IsInstanceOfType(raw)) return raw;
            if (underlying == typeof(uint)) return Convert.ToUInt32(raw, CultureInfo.InvariantCulture);
            if (underlying == typeof(int)) return Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            if (underlying == typeof(double)) return Convert.ToDouble(raw, CultureInfo.InvariantCulture);
            if (underlying == typeof(bool)) return Convert.ToBoolean(raw, CultureInfo.InvariantCulture);
            return Convert.ChangeType(raw, underlying, CultureInfo.InvariantCulture);
        }

        private static Type RequireType(Assembly asm, string fullName)
        {
            Type t = asm.GetType(fullName, throwOnError: false);
            if (t == null) throw new InvalidOperationException("Required PSADT type not found: " + fullName);
            return t;
        }

        private static CultureInfo ResolveCulture(string name)
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                try { return CultureInfo.GetCultureInfo(name.Trim()); }
                catch { }
            }
            return CultureInfo.CurrentUICulture;
        }

        private static string GetString(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        }

        private static bool GetBool(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null && Convert.ToBoolean(v, CultureInfo.InvariantCulture);
        }

        private static int? GetNullableInt(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : (int?)null;
        }

        private static double? GetNullableDouble(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : (double?)null;
        }

        private static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v as Dictionary<string, object> : null;
        }

        private static List<Dictionary<string, object>> GetDictList(Dictionary<string, object> d, string key)
        {
            var list = new List<Dictionary<string, object>>();
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return list;
            var enumerable = v as IEnumerable;
            if (enumerable == null || v is string) return list;
            foreach (var item in enumerable)
            {
                var itemDict = item as Dictionary<string, object>;
                if (itemDict != null) list.Add(itemDict);
            }
            return list;
        }
    }
}
'@

$refs = @(
    'PresentationFramework',
    'PresentationCore',
    'WindowsBase',
    'System.Xaml',
    'System.Drawing',
    'System.Core',
    'System.Runtime.Serialization',
    'System.Web.Extensions'
)

try {
    Add-Type -TypeDefinition $csharp -ReferencedAssemblies $refs -Language CSharp
    [PackwrightPreviewWorker]::Run($ToolkitPath, $Layout)
} catch {
    $msg = $_.Exception.ToString().Replace('\', '\\').Replace('"', '\"').Replace("`r", ' ').Replace("`n", ' ')
    [Console]::Out.WriteLine("{{ResponsePrefix}}{`"ready`":false,`"error`":`"$msg`"}")
    [Console]::Out.Flush()
    exit 1
}
""";
}
