# Prybar.Projects

Project lifecycle management for Prybar investigation projects.

The files of an investigation in `.prybar-projects/<name>/`. Where only `.iaet-projects` exists, that folder is used.

| Type | Task |
|---|---|
| `ProjectStore` | `project.json`, the list of projects, archiving, and the status found from captures and knowledge |
| `KnowledgeStore` | Reads and writes `knowledge/*.json` |
| `KnowledgeMerger` | Adds results of an analyzer to a knowledge file that people and agents also edit: nothing is removed, a value that somebody changed stays, and one that the last analysis wrote is updated |
| `RoundStore` | Plans and findings in `rounds/` |
| `ProjectNames` | Which names a project can have |

`docs/user-guide.md` shows the whole folder.
