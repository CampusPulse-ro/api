# Room locations (CampusPulse-ro/api#66)

Which UPT building each timetable room is in, and on which floor, so the apps can say "B528A: Electro B, floor 5"
and open directions. Curated by hand from the sources below (research of 2026-11-23, corrected 2026-11-30). The API
builds both files into its assembly (`RoomLocations`) and serves them on rooms and classes: **a correction is a change
here and a deploy**, no import. A test reads the files on every build and fails on a mistake (a building that isn't
listed, a floor without its confidence, a code the import wouldn't write).

## Files

- `buildings.json`: the 13 buildings. The API reads `code`, `name`, `shortName`, `address`, `latitude`, `longitude`;
  the rest is for people: `complex` (Electro, Mecanică, Chimie, Construcții), `osm` (the OpenStreetMap way),
  `coordinateBasis` (which OSM node or centroid the point is), `sources`, `evidence`.
- `room-buildings.json`: one row per room code, as the timetable import writes it: `room`, `building` (a code from
  `buildings.json`, or null), `floor` (0 = ground floor, or null), `confidence`, `floorConfidence` (null exactly when
  `floor` is), `evidence`.

## Confidence

`confidence` is about the building, `floorConfidence` about the floor:

- **confirmed**: a source states it, or states a rule that covers the code (the timetables' room legend: "Bxyz – corp B
  of the Electro building, floor x").
- **likely**: deduced from several sources (a suffix, a teacher's faculty, a typo).
- **unknown**: no source places the room. It has no building and no floor, and the API gives it no location. These
  rooms are listed, never guessed.

Today: 79 confirmed, 3 likely, 2 unknown (`NOKIA`, `FAKELMANN`). Keep the confidence on every row, so a check on
site can raise it (or correct the row).

## Changes from the research files

- **Room codes follow the fixed import** (#66): rooms written with their building now keep their own code.
  - `OROLOGERIE` became `OROLOGERIE-407`, `OROLOGERIE-112` and `OROLOGERIE-114` ("Orol 114" was never captured
    before).
  - `ASPC` is the ground-floor hall only; `ASPC-A303` and `ASPC-A310` (floor 3, likely), `ASPC1` and `P1` ("ASPC P1",
    an ASPC lab like P14 and P17) are their own rooms now.
  - `MPT` became `MPT-M102`; `A0` and `A1` became `MPT-A0` and `MPT-A1` (MPT's amphitheatres, not Chemistry's A1).
  - `SPM-CIDUCOS` (ground floor of SPM, confirmed by the legend) and `FAKELMANN` (the Architecture faculty's
    H. Fakelmann amphitheatre, building not researched: unknown) are new.
  - `MEC` and `SMP205` are gone: the import reads "MEC - M304" as `M304` and the typo `SMP205` as `SPM205`.
  Each added row says so in its `evidence`.
- **Personal names were removed** from `evidence` (teachers' names copied from the timetables, and the student who
  reported the Orologerie correction). The repo is public; the citations stay.

## Corrections

- **2026-11-30, Orologerie:** the point moved 29 m east-north-east, to the centre of the building's multi-storey east
  wing. OpenStreetMap's single "Orologerie - Corp O" outline covers two structures, and its `entrance=main` belongs to
  the low hall to the west. The rooms in the timetable (407 and 112, robotics) need the tall wing, which the new
  robotics faculty (RIA) also gives as its address. The building and address are unchanged.
- **2026-11-30, M304:** raised to `confirmed`, corp M: Mecanică's own course sheets say "corpul M, et.1, sala M101".
  The floor stays `likely`.

## To check on site

1. Orologerie: that the new point (the east wing) is where room 407 is, and which door students use.
2. `MP` ("room MP - Cadastru"): the building between Construcții and ASPC on str. Ioan Curea (CCTFC), and which wing.
3. `M304`: Mecanică corp M, floor 3?
4. `SPM205` (written `SMP205`): floor 2 of SPM?
5. `303CP` / `304CP`: floor 3 of the new Chemistry building (Chimie Parc), and which entrance.
6. `D011` and `P08-CP`: corp D of Electro, and Chimie Parc's ground floor.
7. Where "sala Nokia" is; the floors of `D1`, `MPT-A0`/`MPT-A1`, `A2`/`A3` (Chimie), `MPT-M102`, `MP`, `ASPC1`,
   `ASPC5`; ASPC's postal address (Ioan Curea 1, Petre Râmneanțu 2 or Traian Lalescu 2: the coordinates are right
   either way).

## Sources

- The AC timetables' room legend, sheet `Legenda sali` (via https://ac.upt.ro/orare/, UPT login; cited, never
  committed).
- UPT campus map: https://media.upt.ro/Harta%20Campusului%20UPT.pdf
- AC admission room locations 2025: https://admitere.ac.upt.ro/uploads/amplasare-sali-de-examen-reguli-acces-2025.pdf
- Mecanică: https://upt.ro/img/files/rapoarte/2019/Raport_Decan_Mecanica_2019.pdf,
  https://mec.upt.ro/wp-content/uploads/2025/09/Deschiderea-anului-universitar-2025-2026.pdf,
  https://mec.upt.ro/wp-content/uploads/2026/05/Fisele-disciplinelor.pdf,
  https://mec.upt.ro/wp-content/uploads/2026/07/Anexa_Anexa-Fisa-Laboratoare_TCM-2026_v.pdf
- MPT: https://www.upt.ro/img/files/anuare/2011/7_MPT-2011.pdf, https://mpt.upt.ro/pdf/Ghidul-studentului-MPT.pdf,
  https://mpt.upt.ro/wp-content/uploads/2026/02/Raport_decan_pt-anul_2025.pdf
- Chemistry: https://chim.upt.ro/, https://adrvest.ro/wp-content/uploads/2019/02/Comunicat-de-presa.pdf,
  https://chim.upt.ro/wp-content/uploads/2024/09/Monografie_70_ani_facultate.pdf,
  https://chim.upt.ro/wp-content/uploads/2026/06/Program-Simpozion-Studentesc_2026.pdf
- Construcții: https://www.ct.upt.ro/en/cctfc/index.htm, the amphitheatre schedule
  https://www.ct.upt.ro/studenti/orare/files/grafic/1.%20AMFITEATRE%20GRAFICUL%20SALILOR%20SEM%201%202026-2027.pdf
- IEE: https://iee.upt.ro/sites/default/files/orar/ghidul-studentului-ee.pdf and its room timetables
- Robotics (RIA): https://ria.upt.ro/
- Each building's row lists its own sources.

## Attribution

Coordinates and building outlines: **© OpenStreetMap contributors**, available under the Open Database License
(ODbL), https://www.openstreetmap.org/copyright. The OSM way of each building is in `buildings.json`. An app that shows
these coordinates on a map, or derives data from them, keeps this attribution.
