# Windows Sandbox check

Before testing a deployment, Packwright installs and removes `Packwright-Sandbox-Check.msi` with Windows Installer. It installs [check.txt](check.txt) under `Program Files\Packwright Sandbox Check` using `ALLUSERS=1`. If this check fails, troubleshoot Sandbox first.

## Rebuild the embedded MSI

From the repository root with `wixl` on your path, run the following commands.

```sh
cd tools/SandboxCheck
wixl -a x64 -o ../../src/Packwright.Core/Resources/sandbox-check.msi sandbox-check.wxs
```

Keep the product ID in [sandbox-check.wxs](sandbox-check.wxs) in sync with `SandboxPrep.CheckProductCode` in [SandboxPrep.cs](../../src/Packwright.Core/Packaging/SandboxPrep.cs). Rebuild Packwright to embed the new MSI.
