# Importing a semester's timetable

The faculty publishes each semester's timetables as Excel workbooks, shared with UPT accounts only
(CampusPulse-ro/api#5). The API has an import for them: a mode of the API binary, run by hand, never by
the app or a deploy.

**Never commit the faculty's files or the overrides file.** Both describe UPT-only data, and this repo
is public. Keep them in a private folder outside the clone. The tests build small synthetic workbooks
of their own (`tests/CampusPulse.Api.Tests/TimetableWorkbook.cs`). Every name, subject and room in them,
and in the examples below, is invented.

## Running it

```bash
# Locally, against your dev database (ConnectionStrings__Postgres, as for the app):
dotnet run --project src/CampusPulse.Api -- import-timetable --overrides ../private/overrides.yaml --parse-only ../private/*.xlsx
dotnet run --project src/CampusPulse.Api -- import-timetable --overrides ../private/overrides.yaml --dry-run ../private/*.xlsx

# On the Pi, with the release an environment runs (deploy/pi/README.md):
campuspulse-import-timetable stage --overrides overrides.yaml --dry-run Timetable*.xlsx
campuspulse-import-timetable stage --overrides overrides.yaml Timetable*.xlsx
```

- **`--parse-only`** reads the files and prints everything it found, plus every warning. It needs no
  database: use it while writing the overrides.
- **`--dry-run`** does everything a real run does, in a transaction it then rolls back: it prints what
  would change (`+` added, `-` removed), what students would lose, and whether it would be refused.
- **Without either**, it does the same and commits.
- A workbook whose contents (SHA-256), the overrides (SHA-256) and the parser version all match its last
  import is skipped. `--force` imports it anyway.
- **Exit codes:**
  - 0: done, or nothing to do;
  - 1: failed (an error, an unreadable sheet, an unknown workbook);
  - 2: refused, nothing written;
  - 64: usage.

**Read every warning.** Each names its cell (`An 1!K33`), and is either fixed in the overrides or
accepted. Warnings cover:
- one-hour cells;
- unresolved or guessed abbreviations;
- offers without a time;
- a cell with two marks;
- a cell in a group column that became a note;
- repeated group columns;
- overrides that match nothing.

## Workbooks are recognised by their sheets

The overrides' `sources` give each workbook an id of ours and the sheets it holds. A workbook is
whichever source's sheets it has, never its file name: "Timetable (1).xlsx" or "timetable_v2.xlsx"
replaces what "Timetable.xlsx" brought, instead of adding a second copy of every class.

The import refuses, with exit 1:
- a workbook with no known source's sheets, or with sheets of two sources;
- two workbooks of one source in one run;
- a source whose sheets were already imported under another id (changing an id would double every class:
  put the old id back).

## What a re-import keeps, and when it refuses

Per source, importing a new version:

- **replaces** its slots and notes;
- **keeps** its study groups, subjects and offered slots while they're the same:
  - groups by programme, year, series, group and subgroup;
  - subjects by name, ignoring case and diacritics;
  - offers by day, times, room and weeks.

  So students' groups, optional subjects and picks survive;
- **retires** the groups and subjects the workbook no longer has (never deletes them). A student keeps
  them, shown as "no longer offered" (`noLongerOffered` in `GET /me/settings` and `GET /me/subjects`), and
  they leave the pickers. One that comes back in a later import is offered again;
- **deletes** offered slots that changed or went, which clears the picks of them.

Before writing, it counts what students would lose:
- how many students' groups are no longer offered;
- how many chosen subjects are no longer offered;
- how many picks would be cleared;
- which groups with students would lose much of their week: more than a fifth of their classes in the semester, or every class on
  a day without as many elsewhere. Students of the academic year's other semester count too, since they see their group's place in
  both. A workbook saved without its merged cells, or without a day, still has all its groups: only this notices.

If any count is above zero, or a sheet its source lists is missing from the workbook, the run is
**refused** (exit 2, nothing written) until it's run again with `--force`. A renamed subject counts too:
it's a new subject, and the old one is retired.

## How the sheets are read

The grid is the same on every sheet the faculty publishes:

- **Rows:** day blocks of hourly rows labelled `08-09` … `20-21` in column B, the day's name spelled down
  column A (`LUNI`, `MARTI` …, or `MONDAY` …); blank rows separate the days.
  - A block is the day its name says.
  - A sheet whose day names can't be read is read Monday to Friday in order, if it has exactly five
    blocks.
  - Otherwise it's an error, and nothing is written.
- **Columns:** one per subgroup (`1.1`, `1.2`, …), in a header row above the grid, under labels naming the
  series or specialisation. A sheet without group columns (master programmes) is one group.
- **A merged cell is one activity** for every subgroup it covers, for as many hours as its rows. A course
  merged across a whole series is one slot linked to all its subgroups.
- **The text** is the subject, a mark, the teacher, the room and the weeks:
  - marks: `(c)` course, `(l)` lab, `(s)` seminar, `(p)` project, `(c.f.)` facultative course, and
    combinations like `(l+p)`;
  - teacher: initials and a surname (`A. Testescu`);
  - room: after `sala`/`room`, or anything shaped like a room code (`R418a`, `707CP`);
  - weeks: `sapt 1-10`, `(saptamanile 3, 5, 7, 9)`, `weeks 5-14`, `weeks 2 & 4`, `s. 1-7 s. impara`,
    `odd weeks`, `sapt 2-14 pare`, `începand cu a 2-a săptămână`, `2h/12sapt`. Without any, every week. Weeks that come to
    none (`sapt 15-16` in a 14-week semester) skip the activity, with a warning. `par`, `para` or `pare` away from the weeks
    (`(pare)` alone) isn't read, with a warning: set `weeks` in `cells` if it means even weeks.

  The text is often split over a second cell just below with the same width (the room and weeks): that
  cell continues the first.
- **Two marks on separate lines** (`Esperanto (s) …` ⏎ `Volapuk (s) …`) are two activities.
- **A cell without a mark** in a group column is a note, with a warning. The overrides can make it an
  activity (`kind`).
- **One-hour cells, every other week.** Two-hour activities start at even hours (08, 10, …), so 08-10 is
  a block. A two-hour activity that runs every other week is written in one row of its block, alternating
  with what's in the other row.
  - **What counts as alternating:** a one-hour cell whose block's other row has another one-hour cell in
    the same column, or in the same room for another subgroup.
  - **How it's read:** two hours, in the top row's parity (odd weeks by default) or the bottom row's (the
    other parity), each such cell listed in the warnings. A cell whose text states a parity keeps it.
  - `topRowWeeks: even` flips a sheet; `alternate: false` reads its one-hour cells as written; `cells` sets
    any one cell.
  - A one-hour cell with nothing in its block's other row is read as written (one hour, every week), with
    a warning.
- **Abbreviations** (`LSV (l)`) resolve to a course of the same programme on the same sheet:
  1. an alias from the overrides;
  2. a course that names its own abbreviation (`Programare Kotlin - PK`);
  3. initials (`LSV` = *Logica senzorilor virtuali*; acronym words count whole; a trailing number may be
     left out: `TN` = *Teoria nodurilor 1*);
  4. a beginning (`OPT` = *Optica*);
  5. a guess, which warns: the only course with those letters in order (`HS` = *Hidrostatica*).

  A course name with a typo or two of another is read as that one (warned). Names that differ only in a
  number or a numeral like II (*Proiect integrator 1* and *2*) are different subjects.
- **Columns beside the grid** hold offered subjects, each with the times it's offered at, written out:
  `ITSR (l) [R+E] sala R521 Marti 10-12, Joi 8-10`. `[R]`/`[E]` tags say which specialisations.
  - An optional or facultative subject with no time written is placed at its grid position (warned).
  - Columns not given a role hold notes.
- **Optional courses grouped differently from the timetable groups:** the sheet's `optionalSubjects`
  makes their classes on the grid offers to the whole year, whatever column they sit in.
- **A required subject offered beside the grid** (a required course whose labs are listed with the
  optional ones) would read as optional. The sheet's `requiredSubjects` keeps it required: everyone has
  its classes on the grid and picks one of its offered times. Check a sheet's "has classes on the grid
  and is offered here as optional" warnings against the curriculum, since that subject then shows only to
  students who choose it.
- **Everything else** (sport, consultation hours, footnotes, rotas per subgroup written out) becomes a
  note of its programme and year.

## The overrides file

YAML. Unknown keys are refused, so a typo fails the run instead of being ignored. An example (all
values invented):

```yaml
# Two years in a row, written in full. Written another way it would be another academic year.
semester: { academicYear: "2030-2031", number: 1 }

# Semester 1 begins between August and December, semester 2 between January and July, and its weeks may not
# overlap another semester's: a calendar copied from the semester before is refused, also with --force.
# Week 1 starts on a Monday; each following Monday starts the next week, except whole weeks
# (Monday-Friday) inside a break. A break covering part of a week makes those days non-teaching.
# Names are { ro: ..., en: ... }; a plain string is Romanian only (warned: the English UI shows it).
calendar:
  firstWeekStartsOn: "2030-09-30"
  weeks: 14
  breaks: [ { from: "2030-12-23", to: "2031-01-05", name: { ro: "Vacanța de iarnă", en: "Winter break" } } ]   # name optional
  nonTeachingDays: [ { date: "2030-12-02", reason: { ro: "Zi liberă", en: "Public holiday" } } ]

programmes:                   # code -> name (codes are ours)
  ALFA: "Programme Alfa"
  MDATA: "Master MDATA"

sources:                      # workbook id -> the sheets it holds (how a workbook is recognised)
  main: { sheets: ["An 1", "An 1 MDATA"] }

sheets:                       # by sheet name; a sheet no source lists, or not listed here, is skipped
  "An 1":
    year: 1
    columns:                  # group-header label as written -> programme (and series)
      "Seria 1 (X)": { programme: ALFA, series: X }
      "Seria 2 (Y)": { programme: ALFA, series: Y }
    columnRoles:              # column letter -> optional | facultative | pickSlot | notes | grid
      Q: facultative
    tags: { R: ROB, E: SUB }  # an optional lab's [R]/[E] -> programme
    aliases: { GEO: "Geometria fractalilor" }
    optionalSubjects: ["Vizualizare stiintifica"]   # its grid classes are offers to the whole year
    requiredSubjects: ["Logica senzorilor virtuali"]   # required, though column Q offers its labs
    topRowWeeks: odd          # (default) a one-hour alternating cell in the top row: odd weeks
    alternate: true           # (default) false reads one-hour cells as written
  "An 1 MDATA": { year: 1, programme: MDATA, columnRoles: { E: pickSlot } }   # one group
  "Legend": { skip: true }

cells:                        # by the cell's top-left "Sheet!A1"
  "An 1!K33": { text: "Optica", end: "10:00", weeks: even }   # text: the cell must start with it, or this is ignored
  "An 1!C29": { text: "Teh.avans.", kind: course }            # a class written without its mark
  # also: skip, asNote, subject, start, room, teacher, note
rooms:
  K210: { capacity: 120 }     # building and floor are read from data/rooms/ (README "Room locations"), not from here

campusVirtual:                # each subject's Campus Virtual course: see "Campus Virtual courses" below
  search: ["S1-X-FAC"]        # the catalog's shortname prefixes (the script's input)
  codes: { ALFA: [ALFA, COMUN] }   # programme -> its codes in shortnames (default: the code without punctuation)
  courses:                    # programme -> year -> subject name (as the import reads it) -> its course
    ALFA:
      1:
        "Geometria fractalilor": { id: 4101, shortname: "S1-X-FAC-ALFA1-GF" }
        "Logica senzorilor virtuali": { id: 4105, hand: true }   # set by hand; the script keeps it
```

An override whose `text` doesn't match the cell is ignored with a warning (the address moved in a newer
file). Cells, aliases and optional subjects that match nothing, and sheets no source lists, are warned.

Column roles:
- **optional:** optional subjects, each offered at several times. A student opts in and picks one.
- **facultative:** the same, marked facultative.
- **pickSlot:** labs everyone has, at one of several times (master sheets). The course on the grid stays
  for everyone.
- **notes:** text shown with the timetable.
- **grid:** a column of the grid. A sheet without group columns uses this for its own.

## Campus Virtual courses

Each subject can link to its course on Campus Virtual (cv.upt.ro, UPT's Moodle): the timetable endpoints
give every class and subject a `campusVirtualUrl` (`https://cv.upt.ro/course/view.php?id=<id>`, null when
the subject has no known course). The import takes the course ids from the overrides' `campusVirtual`
section and stores them on the subjects (`Subject.CampusVirtualCourseId`). The import never reaches
cv.upt.ro itself: the Pi's egress guard allows only sign-in and push.

`scripts/campus-virtual-courses.py` (Python, standard library only) writes that section once per semester:

```bash
# 1. The subjects the import reads, as JSON (no database; wherever the API builds):
dotnet run --project src/CampusPulse.Api -- import-timetable --overrides ../private/overrides.yaml --parse-only \
    --subjects-json ../private/subjects.json ../private/*.xlsx
# 2. Match them to the catalog and rewrite the campusVirtual section (--dry-run prints it and writes nothing):
python3 scripts/campus-virtual-courses.py --subjects ../private/subjects.json --overrides ../private/overrides.yaml \
    --env-file ../private/moodle.env
# 3. Import as usual. The overrides changed, so no --force is needed.
```

- **The export is of one file:** it records the overrides' SHA-256, and the script refuses to rewrite a file
  that changed since (export again). So edit the file, then export, then run the script. `--subjects-json` is
  not written when a sheet has errors.
- **The token:** any student's `moodle_mobile_app` token, as `MOODLE_TOKEN` in the environment or in the
  `--env-file` (`KEY=VALUE` lines). The script calls only the read-only `core_course_search_courses`, sends
  the token in the body of an https POST to cv.upt.ro and nowhere else (a `MOODLE_URL` naming another host is
  refused), and never prints or writes it.
- **The search:** every course whose shortname starts with one of `campusVirtual.search` and a dash. Write
  `search` (and `codes`, where a programme's courses sit under more than one code) by hand once; the import
  checks their shape and the script keeps them.
- **The matching:** a shortname names the programme and year after the prefix
  (`S1-X-FAC-ALFA1-O-GF` is ALFA, year 1). A subject is matched among the courses of its programme's codes
  and year:
  - 1.0: the same name, ignoring case, diacritics, a note in brackets and a series suffix (roman numerals
    read as digits);
  - 0.95: the course's abbreviation is the subject's name (`LSV`) or the one the sheet uses (3 letters or more);
  - 0.9: the subject's words abbreviate the course's, one for one (`Secu. aplic. mobile`);
  - 0.85: all the words of one name are in the other; 0.8 and up: the spelling, but only when every word of the
    subject's is in the course's name, maybe misspelt.

  Names with different numbers (`1` and `2`, `I` and `II`) never match. Two courses within 0.05 of each other,
  or one placed by abbreviation alone against one that fits by name, make the subject ambiguous. A subject it
  can't place among its own courses gets another programme's course only under exactly its name, at the same
  level (search prefix), and of the same year or of no programme (a course two programmes share).
- **What it prints:** the counts (matched, ambiguous, unmatched, kept by hand), **every match under 1.0 with
  its score** (check those), the matches to another programme's course, the subjects left out, and what changed
  against the file (`-` entries gone, `~` entries whose course changed). *Ambiguous* means two courses fit
  equally well (one per series, say); *unmatched* means none does. Neither gets an entry.
- **By hand:** an entry with `hand: true` is kept as it is on the next run. Use it to pick one of an
  ambiguous subject's courses, to link an unmatched one, to correct a wrong match, or, without an `id`, to say a
  subject has no course. Comments inside the section are kept: one above an entry stays with it.
- **The file** is replaced in one step, the previous version kept as `overrides.yaml.bak`.
- **The import** prints `-- Campus Virtual: N of M subjects have a course` with the subjects that have none,
  and adds the count to the run's summary. An entry naming no subject of its programme's year is warned
  (the subject's name changed). Unknown keys are refused here too.
- **Tests:** `python3 -m unittest discover -s scripts/tests` (run by CI), against invented catalogs.
  `scripts/tests/fixtures/campus-virtual-section.yaml` is the script's output, and the .NET tests parse it.
