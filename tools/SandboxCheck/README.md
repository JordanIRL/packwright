# Sandbox check package

`sandbox-check.wxs` is the source of the small Windows Installer package that every Windows Sandbox run installs and removes first, to show that the sandbox can install apps. It installs `check.txt` into `Program Files\Packwright Sandbox Check`.

The built package is embedded in Packwright.Core as `Resources/sandbox-check.msi`. To rebuild it:

```shell
cd tools/SandboxCheck
wixl -a x64 -o ../../src/Packwright.Core/Resources/sandbox-check.msi sandbox-check.wxs
```

Keep the product code in `sandbox-check.wxs` the same as `SandboxPrep.CheckProductCode`. The runs install it with `ALLUSERS=1`.
