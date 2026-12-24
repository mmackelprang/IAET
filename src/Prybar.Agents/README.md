# Prybar.Agents

Agent dispatch and coordination for multi-round Prybar investigations.

Rounds of an investigation in code: `RoundExecutor` gives the tasks of a round to `IInvestigationAgent` objects,
`FindingsMerger` puts their findings together, `InvestigationLog` keeps a log, and `HumanInteractionBroker` asks a person.

**No command uses this library yet.** Today Claude Code runs the agents, with the instructions in the folder `agents/`.
`prybar round status` reads the files of a round through `RoundStore` in `Prybar.Projects`.
