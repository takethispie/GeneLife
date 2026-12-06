# The intent dial is a wheel in the middle of the screen, toggled by R

- **Status:** done
- **PR:** #188

## Context

The client's intent dial is a **400×380 card of buttons in the top-right corner**
(`GeneLife.Desktop scripts/hud/IntentDial.cs`), and it appears only once a player session is bound.
The GDD draws something else: `docs/GDD/mockups/01-world-hud.html` puts a **radial wheel** in the
middle of the play surface — a 52 px ink hub labelled `M intend` over a 330 px scrim disc and a
200 px dashed ring, with six 132×34 verb items on spokes, each carrying its cause in mono under the
verb (`35 min · ₡ 6.50 · pantry`, `needs a store · ₡ 34.15`), the chosen item accented and the
impossible one dimmed to 45 %. `docs/GDD/mockups/00-design-language.html` adds the numbers: 180 ms
open (opacity + 6 px), 132×34 targets with 8 px gaps, and a keyboard chord for every verb.

The owner has ruled (2026-12-05) that **the client matches the mockups**, so the client changes here,
not the mockup. The owner also fixed how it is summoned: **the R key shows the dial in the middle of
the screen, and R latches** — pressing R again hides it. It is not a right-click-on-a-genos gesture and
it is not a corner panel.

The rules the shipped dial already has, and that the wheel must keep, are in
`GeneLife.Desktop docs/intent-dial.md`: rows are the catalogue's entries **verbatim**, one row per
entry; a press sends only where the typed payload is empty by the server's own record or the
catalogue's `targetHint` names the id, otherwise the row is shown and sends nothing and says so; a
refusal renders the client's sentence for the server's code (never the server's prose); a 202 reads as
queued and an applied action reads `… — Applied at tick N.`

## Acceptance

- **R shows the dial, centred**, and **R again hides it** — a latch, not a hold: the dial stays up
  until R is pressed again (or Esc, which is the client's "back"). No genos needs to be selected and
  no click is required to open it.
- **The wheel is the mockup's geometry**: hub, scrim disc, dashed ring, one item per catalogue entry
  placed on the ring, spokes, the chosen item accented, an entry the catalogue publishes but cannot be
  sent dimmed. Items are 132×34 with 8 px gaps; the open/close transition is 180 ms.
- **The centre placement is derived, not restated**: the wheel's centre and its disc/ring/items come
  from one placement rule read by the live client and by the gate, at 1920×1080 (the AC-3 floor and
  reference) and at 2560×1440, for every supported UI scale.
- **Every row still comes from the server's catalogue** and every press still goes through the one
  commit path (`PlayerSession.SubmitVerbAsync`), with the target-hint and refusal rules unchanged.
- **A gate proves it**: the dial's flag asserts that R latches it (open, still open after a frame, then
  closed), that the wheel's rect is centred at the reference size, and that no row is drawn outside the
  disc. A negative control makes that gate fail.
- **The docs follow**: `docs/intent-dial.md` describes the wheel and the R latch instead of the corner
  card, and the keyboard map in `docs/GDD/00-design-language.html`'s chord table (and the client's own
  input map) list R for the dial.

## References

- `docs/GDD/mockups/01-world-hud.html` — the wheel, drawn (the `.dial` block).
- `docs/GDD/mockups/00-design-language.html` — 132×34 targets, 8 px gaps, 180 ms, chords.
- `docs/GDD/07-ui-ux.md` §7.2.2 — the interaction models the dial belongs to.
- `GeneLife.Desktop` `docs/intent-dial.md` — the shipped dial's payload, refusal and result rules.
- `GeneLife.Desktop` `scripts/hud/IntentDial.cs`, `scripts/hud/DialModel.cs`, `scripts/hud/DialSubmit.cs`.
