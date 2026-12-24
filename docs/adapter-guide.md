# Target Adapters: Not Connected Yet

`IApiAdapter` in `Prybar.Core` is meant for knowledge about one target, such as a readable name for each of its endpoints. **Only the interface exists.** Nothing in Prybar calls it: not the capture, not the catalog, not the exports. An adapter that you register has no effect.

```csharp
public interface IApiAdapter
{
    string TargetName { get; }
    bool CanHandle(CapturedRequest request);
    EndpointDescriptor Describe(CapturedRequest request);
}

public sealed record EndpointDescriptor(
    string HumanName,
    string Category,
    bool IsDestructive,
    string? Notes);
```

## What to use today

- **Names and notes for endpoints:** write them to `knowledge/endpoints.json` of the project. The dashboard and the agents read them from there.
- **A new kind of stream:** implement `IProtocolListener` and add it to the lists in `CaptureCommand` and `InvestigateCommand`. See [Prybar.Capture](../src/Prybar.Capture/README.md).
- **Sign-in for a replay:** register an `IReplayAuthProvider`, in `Program.cs` for `prybar replay` and in `ExplorerApp` for the Replay button of `prybar explore`. See [Prybar.Replay](../src/Prybar.Replay/README.md).

## What is missing to connect it

1. A place that calls the first adapter whose `CanHandle` returns `true`. `SqliteCatalog` groups the requests, and `ExportContext` prepares the exports.
2. A place to store or carry the `EndpointDescriptor`. The catalog has no columns for it.
3. A way to load adapters. `Program.cs` registers all services in code, and there are no plug-ins.
