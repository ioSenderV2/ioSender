# Macro & program directives — the one-page reference

Directives are comment-shaped lines that **the sender consumes** — they never reach the
controller. They work in anything ioSender streams: `.macro` files, macros typed into the macro
editor, Work Order / wizard-generated programs, and plain g-code opened with Load File. Line
numbers don't matter (`N20 (PREREQ, ...)` works), case doesn't matter.

Parser of record: `CNC Core/MacroRunner.cs` (`RecognizeDirective`, `EvalPrereq`,
`ParsePromptField`, `RunMBox`). If this page and the code disagree, the code wins — fix the page.

---

## `(PREREQ, condition, condition, ...)`

Checked on Cycle Start, **before any motion**. Multiple `(PREREQ ...)` lines accumulate. Any
unmet condition refuses the run with a dialog listing every failure. Conditions:

| Condition | Meaning |
|---|---|
| `connected` | A controller is connected (state is known) |
| `noalarm` (or `notalarm`) | Machine is not in an alarm state |
| `idle` | Machine state is Idle |
| `homed` | Homed — prefers the fresh `$#` `[HOME:...]` mask; falls back to live state if `$#` can't be read |
| `tlo` (or `tloref`) | The tool-length-offset reference is set |
| `nog92` | **No** G92 offset is active (refused, never auto-cleared — whose G92 it is, is the operator's call) |
| `G28`, `G30`, `G54`–`G59.3` | That stored position / WCS origin is **set** (any axis non-zero in `$#`) **and reachable** under the current soft limits — "set but unreachable" is a refusal with the numbers |
| `G92` | A G92 offset **is** set (the inverse of `nog92`) |
| anything else | Required `$I` `[NEWOPT:...]` build option, matched exactly and case-sensitively — e.g. `EXPR`, `TC`, `SD`, `WCSROT`, `ATC=1` |

Example — the standard header every generated program gets:

```
(PREREQ, connected, homed, noalarm)
```

## `(PROMPT name, default[, label])` — input parameters

This is the parameter-definition syntax. Every field-form `(PROMPT ...)` in the program is
collected into **one entry form** shown before the run starts (duplicates by name are merged).
The entered value then replaces every `#<_name>` reference **at send time** — the stored program
text is never modified, so re-running re-asks.

- **name** is normalized to a *global* named parameter: `radius`, `_radius`, `#_radius` and
  `#<_radius>` all mean `#<_radius>` — a leading underscore is forced, because only global
  parameters survive into controller-side files.
- **default** is optional (omitted = `0`). It is what an unattended run or Check mode uses.
- **label** is optional (omitted = the name) — the text beside the input box.

```
(PROMPT _pass_depth, 1.5, Depth per pass)
(PROMPT _feed, 600, Cutting feed mm/min)
G1 Z-#<_pass_depth> F#<_feed>
```

## `(PROMPT)` — bare, no arguments

A different thing entirely: a **mid-program checkpoint**. The stream pauses at this line and
asks the operator to continue; Cancel aborts the run. Nothing is defined, nothing substituted.

## `(MBOX, message)` and `(MBOX, OK|OKCANCEL|YESNO, message)`

A mid-program operator hold. The stream stops at this line until the dialog is answered —
deliberately **non-modal and non-focus-stealing**, so jogging works while it is up (that is why
these prompts can say "jog over the target, then click OK").

- No button word, or `OK`: acknowledge-only.
- `OKCANCEL` / `YESNO`: Cancel / No **aborts the run**.
- Empty message renders as "(no message)".

```
(MBOX, OKCANCEL, Fit the V-bit and set work zero. OK to cut, Cancel to abort.)
(WAITIDLE)
```

## `(WAITIDLE)`

A barrier: lines after it are held back until the machine is **genuinely Idle** — use it when
the next line depends on the previous motion having physically finished (typically right after
a park move, before an `(MBOX ...)`). **Exact form required**: `(WAITIDLE)` and nothing else
inside the parens. `(WAITIDLE some comment)` is an ordinary comment — that looseness once armed
a barrier off a prose comment on real hardware, so the strictness is deliberate.

---

## Related plumbing worth knowing

- **`@path` file reference**: a macro whose entire body is `@<path>` runs that file's current
  contents, re-read on every run. Relative paths resolve against the config folder; an
  extensionless reference gets `.macro` appended.
- **Paren flattening**: inner parentheses anywhere between a line's outer parens become square
  brackets at load — grblHAL (and the sender's own parser) end a comment at the FIRST `)`, so
  `(MBOX, ... (1/4") ...)` would otherwise truncate and garble. Write `[1/4"]` or let the
  sanitizer do it.
- **Length limit**: ordinary over-long pure-comment lines are shortened to stay under the
  controller's line buffer. Directive lines are exempt (they never reach the wire).
- **Not sender directives**: `(MSG, ...)` and — with the `EXPR` build option — `(PRINT, ...)`
  with `#`-parameter substitution are **firmware** features; those lines DO go to the wire and
  the controller renders them. Keep `!` and `~` out of any comment text that gets streamed:
  they are grbl realtime bytes (feed hold / cycle start) wherever they appear.
- **O-word flow control** (`o100 if/while/sub`) is never streamed — grblHAL only runs it from a
  file on the controller's own filesystem. A macro that needs it must live on the controller
  (littlefs/SD), reached via `@` or `G65`.
