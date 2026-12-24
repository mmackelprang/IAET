# Prybar.Diagrams

Mermaid diagram generation from captured API investigation data.

Mermaid diagrams as text. Each generator is a static class.

| Type | Diagram | Used by |
|---|---|---|
| `DataFlowDiagramGenerator` | Way of network and Bluetooth data through an app | `prybar apk` with `--trace-dataflow` |
| `SequenceDiagramGenerator`, `StateMachineDiagramGenerator`, `DependencyGraphDiagramGenerator`, `DataFlowMapGenerator` | Requests in order, states, dependencies, data flow | No command yet |
| `ConfidenceAnnotator` | Marks how certain a part of a diagram is | No command yet |

`prybar apk analyze` and `prybar native analyze` write two more (`api-architecture.mmd`, `jni-bridge.mmd`) with code of their own in
`Prybar.Cli`. The other diagrams of an investigation are written by the agent `agents/diagram-generator.md`.
