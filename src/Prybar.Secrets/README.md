# Prybar.Secrets

Secure credential storage and retrieval for Prybar investigation projects.

The secrets of a project.

| Type | Task |
|---|---|
| `DotEnvSecretsStore` | Reads and writes `KEY=value` lines in `.env.prybar` of the project. An `.env.iaet` file is read too, and stays in use when it is the only one |
| `GitGuard` | Adds `.env.prybar` and `.env.iaet` to `.gitignore` when a project has one, and copies a line for `.iaet-projects` to the new name. It does not add captures or knowledge |
| `SecretsRedactor` | Replaces the stored values in a text with `<REDACTED:KEY>`. Values shorter than 4 characters are left out |

The files are not encrypted. Secrets that nobody stored are found by `TrafficRedactor` and `SecretRedactor` in `Prybar.Export`.
