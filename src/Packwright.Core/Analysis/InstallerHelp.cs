using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Packwright.Core.Models;

namespace Packwright.Core.Analysis;

/// <summary>Runs an installer with its help switch, reads what it prints or shows, and closes it.</summary>
public static class InstallerHelp
{
    /// <summary>How long the installer gets to show its help before Packwright closes it.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

    /// <summary>How long to wait for the last lines the installer printed once it has been closed.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The switch that asks this installer for its help, or null with a reason when running it would be pointless
    /// or unsafe: some installers install straight away whatever they're given.
    /// </summary>
    public static string? ArgumentFor(InstallerAnalysis a, out string reason)
    {
        reason = string.Empty;
        switch (a.Framework)
        {
            case InstallerFramework.Squirrel or InstallerFramework.ElectronNsis:
                reason = "This kind of installer installs the app as soon as it starts, so Packwright doesn't run it to ask for help.";
                return null;
            case InstallerFramework.Nsis:
                reason = "NSIS installers have no help screen. They always install silently with /S.";
                return null;
            case InstallerFramework.QtInstaller:
                return "--help";
            case InstallerFramework.InstallBuilder:
                return "--help";
            case InstallerFramework.Install4j or InstallerFramework.InstallAnywhere:
                return "-h";
            case InstallerFramework.SevenZipSfx or InstallerFramework.WinRarSfx:
                reason = "Self-extracting archives unpack and run their contents, so Packwright doesn't run them to ask for help.";
                return null;
        }

        if (a.Kind != InstallerKind.Exe)
        {
            reason = "Only EXE installers have help to read.";
            return null;
        }

        return "/?";
    }

    /// <summary>Turns what the installer showed into a finding, with the switches it lists.</summary>
    public static HelpFinding FromText(string argument, string text)
    {
        var clean = Clean(text);
        var mentions = SwitchText.FromHelp(clean);
        return new HelpFinding
        {
            CheckedUtc = DateTime.UtcNow,
            Argument = argument,
            Text = clean.Length > 4000 ? clean[..4000] : clean,
            Switches = [.. mentions.Switches],
            Problem = mentions.Any
                ? string.Empty
                : clean.Length == 0
                    ? $"It didn't print or show anything when started with {argument}."
                    : $"It showed a window when started with {argument}, but no list of switches.",
        };
    }

    /// <summary>Adds the switches the help lists to the installer's suggestions.</summary>
    public static void Apply(InstallerAnalysis analysis, HelpFinding finding)
    {
        analysis.Help = finding;
        analysis.SwitchCandidates.RemoveAll(c => c.Source == SwitchSource.InstallerHelp);
        var mentions = new SwitchMentions(finding.Switches, []);
        if (SwitchText.Suggest(mentions, SwitchSource.InstallerHelp, $"The installer's own help ({finding.Argument}) lists these switches.") is { } candidate)
        {
            SwitchSuggestions.Add(analysis, candidate, "The installer's own help lists the same switches.");
        }
        else
        {
            SwitchSuggestions.Order(analysis);
        }
    }

    private static string Clean(string text)
    {
        var lines = (text ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
            .Select(l => l.Replace("\t", "    ").TrimEnd())
            .Where(l => l.Trim().Length > 0);
        return string.Join('\n', lines).Trim();
    }

    /// <summary>Starts the installer without elevation, collects its console output and window text, then closes it.</summary>
    public static async Task<HelpFinding> ReadAsync(string installerPath, string argument, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var work = Path.Combine(Path.GetTempPath(), "Packwright", "Help", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        try
        {
            var start = new ProcessStartInfo(installerPath)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = work,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            start.ArgumentList.Add(argument);

            // Run as the signed-in user even when the installer asks for administrator rights: it can't change the computer.
            start.Environment["__COMPAT_LAYER"] = "RunAsInvoker";

            Process process;
            try
            {
                process = Process.Start(start) ?? throw new InvalidOperationException("The installer didn't start.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 740)
            {
                return new HelpFinding { CheckedUtc = DateTime.UtcNow, Argument = argument, Problem = "This installer only runs as administrator, so Packwright can't ask it for help without letting it change the computer." };
            }
            catch (Win32Exception ex)
            {
                return new HelpFinding { CheckedUtc = DateTime.UtcNow, Argument = argument, Problem = $"The installer didn't start: {ex.Message}" };
            }

            using (process)
            using (var job = Native.TryCreateKillOnCloseJob(process))
            {
                var startedAt = DateTime.UtcNow;
                const int maxOutputChars = 64 * 1024;
                var output = new StringBuilder();
                void AppendOutput(string? line)
                {
                    if (line is null)
                    {
                        return;
                    }

                    lock (output)
                    {
                        var remaining = maxOutputChars - output.Length;
                        if (remaining <= 0)
                        {
                            return;
                        }

                        if (line.Length + Environment.NewLine.Length <= remaining)
                        {
                            output.AppendLine(line);
                        }
                        else
                        {
                            output.Append(line, 0, Math.Min(line.Length, remaining));
                        }
                    }
                }

                process.OutputDataReceived += (_, e) => AppendOutput(e.Data);
                process.ErrorDataReceived += (_, e) => AppendOutput(e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();

                var family = new HashSet<int> { process.Id };
                var windowText = string.Empty;
                var lastChange = DateTime.UtcNow;
                var deadline = DateTime.UtcNow + Timeout;
                try
                {
                    while (DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(400, ct);
                        var activePids = job is not null ? job.GetProcessIds() : RefreshFallbackFamily(family);
                        var text = Native.ReadWindows(activePids);
                        if (text != windowText)
                        {
                            windowText = text;
                            lastChange = DateTime.UtcNow;
                        }

                        var printed = false;
                        lock (output)
                        {
                            printed = output.Length > 0;
                        }

                        var anyAlive = job is not null ? activePids.Count > 0 : Native.AnyAlive(activePids, startedAt);
                        var settled = DateTime.UtcNow - lastChange > TimeSpan.FromSeconds(2);
                        if ((windowText.Length > 0 && settled) || (process.HasExited && !anyAlive && (printed || settled)))
                        {
                            break;
                        }
                    }
                }
                finally
                {
                    var activePids = job is not null ? job.GetProcessIds() : RefreshFallbackFamily(family);
                    if (activePids.Count > 0)
                    {
                        Native.CloseWindows(activePids);
                        await Task.Delay(500, CancellationToken.None);
                    }

                    if (job is not null)
                    {
                        job.Terminate();
                    }
                    else
                    {
                        Native.Kill(family, startedAt);
                    }

                    try
                    {
                        if (!process.HasExited)
                        {
                            process.Kill(entireProcessTree: true);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                        // Already gone.
                    }

                    try
                    {
                        // Drain asynchronous OutputDataReceived/ErrorDataReceived callbacks after exit. A process the installer
                        // started can keep the output open, so the wait has a limit.
                        using var drain = new CancellationTokenSource(DrainTimeout);
                        await process.WaitForExitAsync(drain.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Something still holds the output open. What arrived so far is enough.
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                    {
                        // Process handle no longer valid.
                    }
                }

                string printedText;
                lock (output)
                {
                    printedText = output.ToString();
                }

                return FromText(argument, string.Join('\n', new[] { printedText, windowText }.Where(t => !string.IsNullOrWhiteSpace(t))));
            }
        }
        finally
        {
            try
            {
                Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file still in use stays in the temporary folder.
            }
        }
    }

    private static HashSet<int> RefreshFallbackFamily(HashSet<int> family)
    {
        Native.AddDescendants(family);
        return family;
    }

    private static class Native
    {
        private const uint WmGetText = 0x000D;
        private const uint WmGetTextLength = 0x000E;
        private const uint WmClose = 0x0010;
        private const uint SmtoAbortIfHung = 0x0002;
        private const uint Th32csSnapProcess = 0x00000002;
        private const int JobObjectBasicProcessIdList = 3;
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")]
        private static extern IntPtr SendMessageTimeoutLength(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeoutText(IntPtr hWnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);

        [DllImport("user32.dll")]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry entry);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, ref JobObjectExtendedLimitInfo lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength, out uint lpReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInfo
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInfo
        {
            public JobObjectBasicLimitInfo BasicLimitInformation;
            public IoCounters IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        internal sealed class JobHandle : IDisposable
        {
            private IntPtr _handle;

            public JobHandle(IntPtr handle) => _handle = handle;

            public HashSet<int> GetProcessIds()
            {
                var pids = new HashSet<int>();
                if (_handle == IntPtr.Zero)
                {
                    return pids;
                }

                const int maxPids = 128;
                var size = 8 + (maxPids * IntPtr.Size);
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (QueryInformationJobObject(_handle, JobObjectBasicProcessIdList, buffer, (uint)size, out _)
                        || Marshal.GetLastWin32Error() == 234)
                    {
                        var count = Math.Min(maxPids, Marshal.ReadInt32(buffer, 4));
                        for (var i = 0; i < count; i++)
                        {
                            var pid = Marshal.ReadIntPtr(buffer, 8 + (i * IntPtr.Size)).ToInt64();
                            if (pid is > 0 and <= int.MaxValue)
                            {
                                pids.Add((int)pid);
                            }
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }

                return pids;
            }

            public void Terminate()
            {
                if (_handle != IntPtr.Zero)
                {
                    TerminateJobObject(_handle, 1);
                }
            }

            public void Dispose()
            {
                if (_handle != IntPtr.Zero)
                {
                    CloseHandle(_handle);
                    _handle = IntPtr.Zero;
                }
            }
        }

        public static JobHandle? TryCreateKillOnCloseJob(Process process)
        {
            var handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var info = new JobObjectExtendedLimitInfo
                {
                    BasicLimitInformation = new JobObjectBasicLimitInfo
                    {
                        LimitFlags = JobObjectLimitKillOnJobClose,
                    },
                };
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformation, ref info, (uint)Marshal.SizeOf<JobObjectExtendedLimitInfo>())
                    || !AssignProcessToJobObject(handle, process.Handle))
                {
                    CloseHandle(handle);
                    return null;
                }

                return new JobHandle(handle);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                CloseHandle(handle);
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }

        /// <summary>Adds the processes the installer started, such as the setup it unpacked, to the family.</summary>
        public static void AddDescendants(HashSet<int> family)
        {
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
            {
                return;
            }

            try
            {
                var parents = new List<(int Id, int Parent)>();
                var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
                if (Process32FirstW(snapshot, ref entry))
                {
                    do
                    {
                        parents.Add(((int)entry.ProcessId, (int)entry.ParentProcessId));
                    }
                    while (Process32NextW(snapshot, ref entry));
                }

                bool added;
                do
                {
                    added = false;
                    foreach (var (id, parent) in parents)
                    {
                        if (family.Contains(parent) && family.Add(id))
                        {
                            added = true;
                        }
                    }
                }
                while (added);
            }
            finally
            {
                CloseHandle(snapshot);
            }
        }

        public static bool AnyAlive(HashSet<int> family, DateTime startedAt) => family.Any(id =>
        {
            try
            {
                using var p = Process.GetProcessById(id);
                return !p.HasExited && p.StartTime.ToUniversalTime() >= startedAt - TimeSpan.FromSeconds(2);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
            {
                return false;
            }
        });

        private static List<IntPtr> TopWindows(HashSet<int> family)
        {
            var windows = new List<IntPtr>();
            EnumWindows((hWnd, _) =>
            {
                GetWindowThreadProcessId(hWnd, out var pid);
                if (family.Contains((int)pid) && IsWindowVisible(hWnd))
                {
                    windows.Add(hWnd);
                }

                return true;
            }, IntPtr.Zero);
            return windows;
        }

        private static string TextOf(IntPtr hWnd)
        {
            if (SendMessageTimeoutLength(hWnd, WmGetTextLength, IntPtr.Zero, IntPtr.Zero, SmtoAbortIfHung, 500, out var length) == IntPtr.Zero)
            {
                return string.Empty;
            }

            var size = (int)Math.Clamp(length.ToInt64(), 0, 65535);
            if (size == 0)
            {
                return string.Empty;
            }

            var buffer = new StringBuilder(size + 1);
            return SendMessageTimeoutText(hWnd, WmGetText, new IntPtr(size + 1), buffer, SmtoAbortIfHung, 500, out _) == IntPtr.Zero ? string.Empty : buffer.ToString();
        }

        /// <summary>The titles and text of every visible window the installer shows, with the text of the controls inside them.</summary>
        public static string ReadWindows(HashSet<int> family)
        {
            var text = new StringBuilder();
            foreach (var window in TopWindows(family))
            {
                text.AppendLine(TextOf(window));
                EnumChildWindows(window, (child, _) =>
                {
                    var t = TextOf(child);
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        text.AppendLine(t);
                    }

                    return true;
                }, IntPtr.Zero);
            }

            return text.ToString().Trim();
        }

        public static void CloseWindows(HashSet<int> family)
        {
            foreach (var window in TopWindows(family))
            {
                PostMessage(window, WmClose, IntPtr.Zero, IntPtr.Zero);
            }
        }

        public static void Kill(HashSet<int> family, DateTime startedAt)
        {
            foreach (var id in family)
            {
                try
                {
                    using var p = Process.GetProcessById(id);
                    if (p.StartTime.ToUniversalTime() < startedAt - TimeSpan.FromSeconds(2))
                    {
                        continue;
                    }

                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    // Already gone, or not ours to stop.
                }
            }
        }
    }
}
