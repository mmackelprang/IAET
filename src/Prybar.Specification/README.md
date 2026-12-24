# Prybar.Specification

The specification of an analyzed application: facts with their evidence, and the features, requirements, design
entries, tests and questions that rest on them. `SpecStore` keeps it in the `spec` folder of a project: `spec.json`
holds the specification and is written again by each run, `answers.json` holds what the owner said.

`FactsRun` is `prybar spec facts`: it copies the source and settings with credentials hidden to `spec/evidence`, reads the
facts from these copies, and gives a fact that was found before its earlier id (`FactMerger`).

`program.txt` holds what the metadata of the program says, one fact in each line, and last what it says about its own
build: `ProgramBuild` in `Prybar.Native` reads the path of the PDB file, the processor, whether it was optimized, and the
product, company, copyright and description. The program is read and never loaded. The name of a user in the path is
replaced by `(user)` before anything is stored, also where it is another folder or the name of the file. What is missing gives no line, and what is damaged a note.
A company, copyright or product that a template of Visual Studio writes has a limitation, and so has a build that is not
optimized: that is no proof of a Debug configuration.

`DataFacts` reads tables and procedures from the attributes of LINQ to SQL. A procedure says what it takes and what it
gives back: a number, a value, or rows with their columns. Where the code does not describe it, or a line is hidden, the
fact says so, also for a result column without a name. "; " separates the parts of a value; in a name it has a backslash
before it (`FactParts`). A table or procedure is not left out because another text has its name: it then says that a text
names it. `Reach` says for each use whether anything leads from the entry point to it. It counts a call by name for every
method with this name, so it finds too much rather than too little, and with reflection it says that it cannot tell.

Equal texts in one member are one fact. It says how many of the calls end the line after the text, when not all do.

`ProgramFacts` makes one fact of all errors of one kind in code that a tool wrote, such as the check in the foreign keys of
LINQ to SQL classes. It has the number of places and one quote, and its subject is "generated code". Only a member that
names its tool (`[GeneratedCode]`) or has exactly that check counts, so what a person wrote stays a fact of its own.

After a new build, `CodeChanges` compares the copies of both builds member by member, without comments and white space,
before the earlier ones are replaced. The entries with facts in changed code are kept in `review` of `spec.json` in the
same save as the facts, until a draft sends them again (`EntryReviews`). `goneWithoutChange` has
the facts that are gone although the program is the same, so that no message blames the program for it.

The four documents are written by `SpecDocuments`. `questions.md` has the whole text of every question. `prd.md` has it
once at most, so that it stays short: a question about several defects is one item with all of them, and "Not known" has
ids and titles only.

The words of the owner are a quotation in which only the signs are escaped that Markdown would take for its own
(`OwnerWords`). No other text can begin a line, except in a block of code: a `given`, `when` or `then` with line breaks is
shown there exactly. What three or more tests begin with stands once at the top of `test-plan.md` (`StartingStates`).

When an assembly of the program had C# source before and has none now, the command refuses and changes nothing.
`--accept-missing` goes on and gives up the facts from its code with their ids.

`OwnerRun` stores what the owner says with `prybar spec answer`, `correct` and `decide`. Only these commands write
`answers.json`. The words are stored exactly as given, also a credential in them; only what is printed is redacted.
`EffectiveSpec` puts them together with the entries: a corrected entry has the owner's text and is confirmed. An answer,
a correction and a decision each hold the facts behind the entry at that time, and a decision also its title and text. When
one of them is gone or another one now, the owner is asked again, and the same words confirm what they said.

`lastBuild` holds what the last new build changed in the code (`CodeChanges`), so that a second `spec facts` shows it again.
It also names entries on members that call a changed method. They are a hint, and nothing waits for them.

Entries on code that a new build changed are in `review` (`EntryReviews`) until a draft sends them again. Nothing that the
owner says ends this: it is what they want or know, and nobody compared the entry with the changed code by it. A corrected
entry stays confirmed, with a remark. While a review is open, a draft can change the text of a decided requirement. A draft can also retire an
answered question then. The question goes to `earlierQuestions`, its answer stays in `answers.json`, and `questions.md`
shows both.

A damaged file is reported with its path and never overwritten. The same goes for `spec.json` and `answers.json` with a
`version` that is higher than the one that this Prybar writes.
