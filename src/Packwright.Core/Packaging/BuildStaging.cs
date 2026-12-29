namespace Packwright.Core.Packaging;

/// <summary>Prepare all outputs on the destination volume before replacing any of the previous build.</summary>
internal sealed class BuildStaging(string output) : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(output, $".packwright-{Guid.NewGuid():N}")).FullName;
    private bool _keepForRecovery;

    /// <summary>Holds the same folders as the output folder.</summary>
    public string Root => _root;

    public string Package => Path.Combine(_root, "Package");
    public string Intune => Path.Combine(_root, "Intune");
    public string Sandbox => Path.Combine(_root, "Sandbox");

    public string Remediation => Path.Combine(_root, Generation.RemovalRemediation.FolderName);

    public void Commit()
    {
        // Two builds can prepare files independently, but their renames must never interleave.
        // OpenOrCreate with FileShare.None still blocks concurrent commits while recovering if a crash left the lock file.
        using var guard = AcquireLock(Path.Combine(output, ".packwright.lock"));
        var undo = new Stack<Action>();

        void Move(string from, string to, bool directory = false)
        {
            Action<string, string> move = directory ? Directory.Move : File.Move;
            move(from, to);
            undo.Push(() => move(to, from));
        }

        void Backup(string path, bool directory = false)
        {
            var backup = Path.Combine(_root, "Previous", Path.GetRelativePath(output, path));
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            Move(path, backup, directory);
        }

        // Intune may contain earlier archives and Sandbox may contain user configurations and reports.
        // Replace only the generated files, leaving all other items in place. Optional generated files
        // that this build no longer produces are backed up (and restored if commit rolls back).
        void PublishFiles(string staged, string destination, params string[] optionalFiles)
        {
            if (!Directory.Exists(destination))
            {
                Move(staged, destination, directory: true);
                return;
            }

            var published = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(staged))
            {
                var name = Path.GetFileName(file);
                published.Add(name);
                var target = Path.Combine(destination, name);
                if (File.Exists(target))
                {
                    Backup(target);
                }

                Move(file, target);
            }

            foreach (var name in optionalFiles)
            {
                if (published.Contains(name))
                {
                    continue;
                }

                var stale = Path.Combine(destination, name);
                if (File.Exists(stale))
                {
                    Backup(stale);
                }
            }
        }

        var package = Path.Combine(output, "Package");
        var intune = Path.Combine(output, "Intune");
        var sandbox = Path.Combine(output, "Sandbox");
        var results = Path.Combine(sandbox, "Results");
        var remediation = Path.Combine(output, Generation.RemovalRemediation.FolderName);
        foreach (var folder in new[] { package, intune, sandbox, results, remediation })
        {
            var info = new DirectoryInfo(folder);
            if (info.LinkTarget is not null || (info.Exists && (info.Attributes & FileAttributes.ReparsePoint) != 0))
            {
                throw new IOException($"The output folder '{folder}' is a link. Choose a separate folder for the build.");
            }
        }

        try
        {
            if (Directory.Exists(package))
            {
                try
                {
                    Backup(package, directory: true);
                }
                catch (IOException ex) when (PackageInUseException.IsCause(ex))
                {
                    throw new PackageInUseException(ex);
                }
            }

            Move(Package, package, directory: true);
            PublishFiles(Intune, intune, Generation.DetectionTestGenerator.DetectionScriptFileName, "Icon.png", "Icon.jpg", "Icon.jpeg", IntunePublisher.ResultName);
            PublishFiles(Sandbox, sandbox, Generation.DetectionTestGenerator.DetectionScriptFileName);
            if (!Directory.Exists(results))
            {
                Move(Path.Combine(Sandbox, "Results"), results, directory: true);
            }

            foreach (var path in SandboxConfig.RetiredLaunchers(package, sandbox))
            {
                Backup(path);
            }

            PublishFiles(Remediation, remediation, IntunePublisher.ResultName);
        }
        catch (Exception failure)
        {
            // Never clean up the backups if restoring them is interrupted.
            _keepForRecovery = true;
            Exception? restoreFailure = null;
            while (undo.TryPop(out var restore))
            {
                try
                {
                    restore();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    restoreFailure ??= ex;
                }
            }

            if (restoreFailure is not null)
            {
                throw new IOException($"Couldn't fully restore the previous build. Recovery files are in '{_root}'. {restoreFailure.Message}",
                    new AggregateException(failure, restoreFailure));
            }

            _keepForRecovery = false;
            throw;
        }
    }

    private static FileStream AcquireLock(string lockPath)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (IOException) when (attempt < 120)
            {
                Thread.Sleep(25);
            }
            catch (UnauthorizedAccessException) when (attempt < 120 && File.Exists(lockPath))
            {
                // Closing a DeleteOnClose handle briefly leaves the lock file in STATUS_DELETE_PENDING (ERROR_ACCESS_DENIED).
                Thread.Sleep(25);
            }
        }
    }

    public void Dispose()
    {
        if (_keepForRecovery)
        {
            return;
        }

        try
        {
            FileTree.Delete(_root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked temporary file must not hide a build error or invalidate a completed swap.
        }
    }
}
