# App specification: PRD, design doc and tests from an existing app

Status: approved by the owner on 2026-12-23.

## Why

Old applications often stay in use after their source is lost. Whoever depends on one wants to understand it, to compare
it with others, or to rebuild it in newer, well supported technology. Prybar finds facts about an application today, but
nobody can read those facts as "what does it do, for whom, by which rules, and how do I prove that a new version does
the same".

"The owner" is the person who runs Prybar on an application that they use.

## Goals

- One specification per application, from which the PRD, the design doc and the test plan are written.
- Every statement shows how it is known. The reader can follow it to the evidence.
- Questions for the owner, most important first. An answer is kept and never asked again.
- Suggested integration tests that do not depend on the technology of the rebuild.
- Two specifications can be compared.

## Non-goals

- Writing the new application, or test code for one framework. Both can start from the specification later.
- Certainty about intent. Goals, users and priorities are inferred or come from the owner.
- Calling an AI service from Prybar. As today, agents in Claude Code do the reasoning, and Prybar supplies and checks facts.

## Must not happen

- An invented feature, rule or endpoint. A missing statement is better than a wrong one.
- Prybar starting the application.
- Credentials, or content of an analyzed application, in this public repository.
- A new run that overwrites answers or edits of the owner.

## Approaches

| | Approach | For | Against |
|---|---|---|---|
| A | Agents write the documents straight from the findings | Quick | Hard to check, compare or update |
| **B** | **One structured specification; the documents are generated from it** | Serves both uses; every statement can be checked | More work before the first document |
| C | Record the running application and make tests from that | Best proof for a rebuild | Says little about why; needs a working installation |

B was chosen on 2026-12-23. Recording (C) is added to it as a later step.

## The specification

`<project>/spec/spec.json` holds entries of these kinds. Each has an id that never changes or gets reused.

| Kind | Id | Content |
|---|---|---|
| Fact | `F-` | One thing found, with file, SHA-256, location, a short quote and `EvidenceKind` |
| Feature | `FEA-` | What someone can do with the application |
| Requirement | `REQ-` | One rule that can be tested, belonging to a feature |
| Design | `DES-` | Component, data entity, interface, external system, configuration, or how something runs |
| Test | `TST-` | Given, when, then; the requirements it covers; where the expected result comes from |
| Question | `QUE-` | What is not known, why it matters, a proposed answer, and the entries it affects |

Features, requirements, design entries and tests name the facts or answers they rest on. Their certainty is one of:

- **observed**: seen in a recording of the running application, or stated literally in a file, such as a default in a
  settings file or a usage text
- **from code**: read from its code, also decompiled code (`Derivation` in the existing model). Not seen running
- **inferred**: concluded from facts; the reason is stated
- **confirmed**: the owner said so
- **unknown**: becomes a question

A program's code shows what it is made to do, not that it works. A recording turns "from code" and "inferred" into
"observed", or corrects the entry.

Old behaviour is not always wanted behaviour. A requirement therefore has a decision for a rebuild: **keep**, **change**,
**drop** or **undecided**. Something that looks like a defect becomes a requirement with the actual behaviour, a note, and
a question. Tests describe the actual behaviour until the owner decides otherwise.

### What the owner says

`<project>/spec/answers.json` holds everything from the owner, and only these commands write it:

- `prybar spec answer QUE-3 "..."` answers a question
- `prybar spec decide REQ-14 keep|change|drop ["why"]` sets the decision for a rebuild, with or without a question
- `prybar spec correct REQ-14 "..."` says that an entry is wrong and what is right; the entry becomes "confirmed"

`spec.json` and the documents are output and are written again each time. The documents say so at the top. Nothing from
the owner is stored in them, so nothing can be lost.

### The same finding in a later run

A fact is identified by its meaning, not by its bytes: kind, type and member (or the name of a setting, table or file),
and value. File hash, line and decompiler version are details that may change. An answered question comes back, with its
old answer, only when the value of a fact behind it changes or the fact is gone. A new decompiler version alone does not
reopen anything. Facts from an agent are kept while their quote is still found in the same member. Ids of entries that
disappear are retired.

A new version of the application is a new project with its own specification, so that both can be compared. Answers can
be copied over with `prybar spec answer --from <project>`.

## How it works

1. `prybar native analyze` and the other commands collect knowledge, as today. The new option `--program <file>` takes
   one program instead of a folder: the file, the assemblies that it refers to and that lie next to it, and its settings
   file. Everything else in the folder is only counted. That set is "the application" of the specification.
2. `prybar spec facts --project <p>` turns knowledge into facts with ids. It also writes copies of the source and
   settings to `spec/evidence/` in which credentials are hidden, each with the hash of the original.
3. The new agent `agents/spec-writer.md` reads the facts and `spec/evidence/` only, never the raw files. It adds facts of
   its own with a quote, and writes the other entries.
4. `prybar spec check --project <p>` fails when a named id does not exist, when a quote is not at its location in the
   copy in `spec/evidence/`, or that copy does not belong to the analyzed file, when an entry has no evidence and is not `unknown`, or when a requirement has no test and no
   reason for that. It lists the facts that no entry uses.
5. A second agent, `agents/spec-critic.md`, gets the checked specification and the evidence, and looks for statements
   that the evidence does not support. The check proves that a quote exists; the critic judges what it means.
6. `prybar spec questions` and `prybar spec answer` ask the owner and keep the answers.
7. `prybar export spec --project <p>` writes `prd.md`, `design.md`, `test-plan.md` and `questions.md` to `output/`,
   through the same hiding of credentials as every export. Each has a coverage section: what was read, what was not, and why.

`prybar spec compare --project <a> --with <b>` lists features, requirements, data and interfaces that both have, only one
has, or that differ. An agent proposes which entries match, because two applications name the same thing differently; the
proposal is stored and the owner can correct it.

## New evidence for .NET programs

Step 1 is for a .NET command line program. This builds on pull request #44, which must be merged first: it reads .NET files and stores their C# source.
`ilspycmd` stays optional. Without it a specification can be made, but it has no rules from code and says so.

Pull request #44 gives types, native calls and HTTP calls. The specification also needs, from the assembly and its C# source:

- arguments and defaults, console messages, and exit by exception
- database tables, columns, types, keys and procedures from LINQ to SQL attributes and SQL text, and whether the program reads or writes each one
- connection strings and settings from the `.config` file, with credentials treated as such
- the order of steps in the entry point
- the .NET version it was made for, and which of its parts a current version no longer has

Tables that are only mapped are listed apart from those the program uses.

Some things are not in the files of a program: the code of stored procedures, the real database schema, sample data and
example runs. The specification lists them as missing and asks the owner for them.

## Order of work

1. **Specification for one .NET program:** the new evidence, the format, `facts`, `check`, `export spec`, questions and
   answers, both agents, and plain-language tests. Trial on a program whose original source is known.
2. **Native programs** (C and C++): see below.
3. **Compare** two specifications.
4. **Rebuild checklist:** which requirements of the old application the new one already meets, see below. Added by the
   owner on 2026-12-25.
5. **Recordings by the owner:** a checklist per test. The owner runs the application; Prybar takes in console output,
   exit code, files before and after, database rows before and after, and screenshots. Inferred expectations become
   observed ones, or are corrected. Recordings can hold personal data, so they stay in the project like captures.
6. **Screens and flows** for programs with windows, then websites, then Android.

Each step is a pull request of its own, usable without the next one.

## Native programs

Step 2a brought what the analysis itself was missing:

- Ghidra is used first for 32-bit x86 programs, zword for the others. Ghidra 12.1.4 and zword 0.2.4 were compared on a
  32-bit debug program and on a Windows tool in 32 and 64 bits. For 32 bits, Ghidra gives calls with their arguments and
  texts, and finds functions behind jump tables; zword had 477 calls with unknown arguments in 106 functions, and missed
  `main` of the debug program. For 64 bits, both are usable, and zword needs 1 second instead of 25.
- A debug file (PDB) beside the program or in its recorded folder is copied and given to Ghidra, which refuses one of
  another build. zword's export ignores debug files.
- Functions are own, library or unknown code, by the source files in the debug file. Without one, only known library
  functions are recognized, and the rest is unknown.

Still open for the specification: a function can be decompiled partially, with call arguments that are not known, and
texts can appear as addresses. Replace an address of a text by the text, and say when an argument is not known. An
optimized library function can hold the program's own code, so the specification counts and names library functions
that it does not cover instead of leaving them out.

The specification additionally needs the external interfaces that native code reaches through system calls, and the
messages sent through them. Facts from partial pseudocode have low confidence and say
so. Where the order of the parts of a message cannot be established from the code, that is a question or a recording,
not a requirement.

## Rebuild checklist

For an owner who replaces an old application. It starts from the specification of the old application and shows, for
each requirement, how far the new one is. A requirement is only **done** when all of this holds:

- it is named where the new application implements it
- its tests cover normal, invalid and damaged input, or a reason says why one of these does not apply
- all of these tests passed on the build that is checked, named by its SHA-256
- no question about it is open, and nothing found contradicts it

Otherwise it is **open**, and the checklist names what is missing. The owner's decision counts: **drop** needs no
implementation, **change** needs the wanted behaviour and tests for it, and **undecided** stays open. A new build makes
the passed tests of the old build outdated, so its requirements are open again until the tests are repeated.

Prybar starts neither application. The owner, or a test run of the new project, supplies the results. Until step 5 the
expected results of the old application come from its code or from the owner; the checklist shows which of them were
never seen running. The number of requirements that are done is always shown with the total and the number of open
questions, because a requirement that nobody found cannot be on the list.

The commands, the file format of test results and how requirements are matched to the new application are designed
before this step is planned, after step 3 has shown how well two specifications can be matched.

## How we know that it works

The trial uses a program whose original source is known. The agents that write the specification may not read it.
Afterwards a separate agent compares the two and counts:

- wrong statements: the target is zero, and one wrong requirement means that step 1 is not finished
- behaviour that is missing from the specification, each with the reason
- questions that the specification could have answered itself

The owner then reads the three documents and says whether they could rebuild the program from them.

## Left to the builder

Class layout, JSON details and wording of the output, within the existing stores, evidence types and redaction.
