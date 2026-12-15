namespace Packwright.Core.Packaging;

/// <summary>Prepare all three outputs on the destination volume before replacing any of the previous build.</summary>
internal sealed class BuildStaging(string output) : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(output, $".packwright-{Guid.NewGuid():N}")).FullName;
    private bool _keepForRecovery;

    public string Package => Path.Combine(_root, "Package");
    public string Intune => Path.Combine(_root, "Intune");
    public string Sandbox => Path.Combine(_root, "Sandbox");

    /// <summary>The removal remediation. Each build replaces the previous one, or removes it when there's none.</summary>
    public string Remediation => Path.Combine(_root, Generation.RemovalRemediation.FolderName);

    public void Commit()
    {
        // Two builds can prepare files independently, but their renames must never interleave.
        using var guard = new FileStream(Path.Combine(output, ".packwright.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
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
        // Replace only the generated files, leaving all other items in place.
        void PublishFiles(string staged, string destination)
        {
            if (!Directory.Exists(destination))
            {
                Move(staged, destination, directory: true);
                return;
            }

            foreach (var file in Directory.GetFiles(staged))
            {
                var target = Path.Combine(destination, Path.GetFileName(file));
                if (File.Exists(target))
                {
                    Backup(target);
                }

                Move(file, target);
            }
        }

        var package = Path.Combine(output, "Package");
        var intune = Path.Combine(output, "Intune");
        var sandbox = Path.Combine(output, "Sandbox");
        var remediation = Path.Combine(output, Generation.RemovalRemediation.FolderName);
        foreach (var folder in new[] { package, intune, sandbox, remediation })
        {
            if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget is not null)
            {
                throw new IOException($"The output folder '{folder}' is a link. Choose a separate folder for the build.");
            }
        }

        try
        {
            if (Directory.Exists(package))
            {
                Backup(package, directory: true);
            }

            Move(Package, package, directory: true);
            PublishFiles(Intune, intune);
            PublishFiles(Sandbox, sandbox);
            var results = Path.Combine(sandbox, "Results");
            if (!Directory.Exists(results))
            {
                Move(Path.Combine(Sandbox, "Results"), results, directory: true);
            }

            foreach (var path in SandboxConfig.RetiredLaunchers(package, sandbox))
            {
                Backup(path);
            }

            if (Directory.Exists(remediation))
            {
                Backup(remediation, directory: true);
            }

            if (Directory.Exists(Remediation))
            {
                Move(Remediation, remediation, directory: true);
            }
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

    public void Dispose()
    {
        if (_keepForRecovery)
        {
            return;
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A locked temporary file must not hide a build error or invalidate a completed swap.
        }
    }
}
