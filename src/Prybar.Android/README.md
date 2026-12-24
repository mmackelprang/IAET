# Prybar.Android

Android APK decompilation and static analysis for Prybar investigation projects.

Static analysis of Android apps for `prybar apk`.

| Type | Task |
|---|---|
| `JadxRunner` | Decompiles an APK with jadx, which the user installs |
| `ApkUrlExtractor`, `ApkAuthExtractor` | Addresses, and signs of keys and sign-in |
| `ManifestAnalyzer`, `NetworkSecurityAnalyzer` | Permissions, components, certificate pinning |
| `NetworkDataFlowTracer` | Way of the data from a network callback to the screen, also with Cronet |
| `BleServiceExtractor`, `BleSigLookup`, `BleDataFlowTracer` | Bluetooth services and characteristics, their standard names, and their data |
| `HciLogImporter`, `L2capProtocolExtractor`, `BleCorrelator` | Bluetooth log of a phone, compared with the code |

The extractors look for types of the Android SDK and not for names in the app, because those are often obfuscated. They read
decompiled source with patterns, so their results have a confidence level and are no proof. `BleCorrelator` cannot connect a
handle in the log with a UUID yet and reports such operations as unmatched. `ApktoolRunner` and `ProtoFieldMapper` (field names from
generated protobuf code) are not used by a command. `L2capProtocolExtractor` is called for frames that begin with `0xAB` only.

Native libraries of an app are read by `Prybar.Native`.
