# Prybar.Native

Native binary analysis for Prybar investigation projects: ELF/PE/Mach-O identification, ELF dynamic
symbol tables, string and artifact extraction (URLs, BLE UUIDs, JNI bindings), library fingerprinting,
and one optional decompiler engine. Zword reads PE and Mach-O import and export tables, functions and
pseudocode; Ghidra headless exports functions, call graphs and pseudocode. Both are located, never installed.
The zword adapter is tested with zword 0.2.4.

`AppInventoryScanner` lists the files of a desktop application by content (native, .NET, Electron archive,
Android package, other), and `AppFileAnalyzer` gives each to the analyzer for its kind: native code as above, .NET
files to the metadata reader and ilspycmd (optional, tested with 9.1.0), Electron applications to a bounded asar reader
and `Prybar.JsAnalysis`. With `--program`, only one .NET program, the assemblies next to it that it refers to and its
settings are analyzed. `ProgramBuild` reads what the program file says about its own build. This is what
`Prybar.Specification` starts from. `NativeKnowledge` loads all native findings of a project for
the exports and the dashboard.

Every finding carries `Evidence` (provider, artifact hash, location, confidence, limitations) and
open questions are recorded as `ResidualUnknown` entries rather than dropped.
