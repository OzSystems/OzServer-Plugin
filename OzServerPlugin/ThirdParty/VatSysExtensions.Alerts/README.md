# VatSysExtensions.Alerts (vendored)

The alerts library of [VatSysExtensions](https://github.com/YuKitsune/VatSysExtensions) by Eoin
Motherway, MIT licensed (see `LICENSE`), copied from commit `e220013` (2026-12-24). It shows a
plugin's own alert in a label's warning item, where vatSys shows RAM. `TasAlerts` uses it.

Copied as source, like the toolbox beside it, because the plugin ships as the single
`OzServerPlugin.dll`. Harmony, which it needs, is built into that DLL as a resource
(`Harmony.targets`, `HarmonyLoader`).

The class names, the `VatSysExtensions.Alerts.` Harmony ID prefix and the AppDomain slot must stay as
they are: another plugin's copy of the library knows this one by them, and the two then work together.

What changed from upstream:

- **No sound.** vatSys loops every alert's tone until it is acknowledged, which is too much for a
  wrong TAS. The patch of `Alerts.UpdateAuralAlerts` is left out with everything only it used, so
  vatSys's own code still decides the tone for STCA and the rest. To another copy of the library,
  these alerts report that they want no tone.
- `Support.cs` stands in for `Microsoft.Extensions.Logging` and the `Polyfill` package.
- Not copied: the dependency-injection extension methods.
