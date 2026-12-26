# Nest hold planning

**Reserve all program sheets** on a nest's page (`/Nests/{id}`) creates one hold per
physical sheet the nest cuts, all in one serializable batch: every hold is created, or none is.
The holds are ready for cutting at once; there is no approval step.
The page shows the plan before anything is reserved. It is built by `NestHoldPlanner`
(`MaterialLedger.Web/Pages/Nests/NestHoldPlanner.cs`).

## What OpenNest reports

The plan reads `GET /api/nests/{id}/sheets` on OpenNest.Server. Every field below is optional, so
an older server still works.

- `units`: `inches` or `millimeters`. `OpenNestClient` converts every size (sheets, plates and
  expected remnants) to inches, dividing by 25.4 for millimeters. It then rounds to three places
  to match the ledger's `decimal(10,3)` sizes. Absent or unknown units mean inches.
- `plates[]`: one entry per plate, cut `quantity` times. Each plate has `stockItemCodes`, where
  entry *i* is the ledger `PublicItemCode` that sheet *i* was nested on. Sheets past the end of the
  list are uncoded. Each plate can also have an `expectedRemnant` (`width`, `length`, `source`).
- When `plates` is absent or empty, the plan uses the grouped `sheets[]`: uncoded sheets with no
  expected drops.

## Which materials

The nest's material, grade and thickness resolve through `OpenNestAcceptanceRuleService`:

- An approved exact mapping, `material|grade|thickness`, comes first at rank 0.
- After it come the entries of the material + grade's acceptance rule, at ranks 1..n. Each entry's
  thickness must match within 0.001".

The material card shows which of these applied. It lists each accepted catalog material with its
rank. A material whose family, grade or finish differs from the preferred (first) one is a
substitute. Substitutes are labeled on the plan and in the on-hand list, for example
"A1011 P&O for HR".

When neither a mapping nor a rule exists, holds are blocked. **Map catalog material** still
creates the exact mapping.

## Matching sheets to items

1. **Coded sheets first.** A coded sheet holds exactly that item when the item is still available,
   of an accepted material, and at least the plate's size. A bundle code that repeats holds the
   bundle once for each free sheet. When a coded item can't be held, the sheet is treated as
   uncoded, and the plan gives a notice such as "DROP-1182 is no longer available, matched another
   30 × 52.5 (DROP-2)."
2. **Then uncoded sheets.** Each takes an available item of exactly its size, compared short side
   to short side. Candidates are tried best rank first, then by location code, then by item code.
   An item that a coded sheet already took is not used again.

Any sheet left without an item is a shortage. Shortages open the found-sheet dialog, and no holds
are created. A found sheet is recorded as the preferred accepted material, and then the plan is
checked again.

## Expected drops

When a plate has an `expectedRemnant`, each hold made from that plate stores it in inches as the
reservation's expected remnant, with `sourceType` `OpenNest`. The closeout page prefills it as the
usable-drop measurement. The operator confirms it or overrides it, and it is recorded through
the usual `UsableDropRequest`.
