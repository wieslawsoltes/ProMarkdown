# Lean 4 analysis of ProMarkdown

**All four counterexamples found at `09f6656` now pass as regression tests.** Lean 4.24.0 checked 36 theorems, including two private lemmas, with warnings treated as errors. The Release build completed with zero warnings and errors.

| Validation | .NET 10 | .NET 11 |
| --- | ---: | ---: |
| Existing tests | 602 passed | 602 passed |
| New regression and boundary cases | 43 passed | 43 passed |
| Supplemental model checks | 5 passed | 5 passed |

The Lean files are hand-written models of selected C# decisions. Source review and finite tests connect the models to the implementation. These results do not establish correctness of the compiled binaries, the full parser or Avalonia.

## What changed

### 1. Retained editor callbacks

Editing `old`, loading `new text` and invoking the original commit delegate with `late` used to produce `late text`. The control now keeps `new text` and raises no edit event.

[CreateEditorState](../../src/ProMarkdown/Controls/MarkdownTextBlock.cs#L1049) ties each callback to the active editor session and the render that created it. This covers replacement, both insertion actions, removal and cancellation. The render check also handles plugins that reuse the same session object for a later edit.

[Source.lean](Source.lean#L247) models identities as abstract names. `canceled_ignores_actions`, `old_render_ignored` and `wrong_session_ignored` show that a stale action leaves state unchanged. `current_action_runs` checks the successful path. [MarkdownEditingTests](../../tests/ProMarkdown.Tests/MarkdownEditingTests.cs) exercises retained delegates, reopening, cancellation and successful edits through the control.

### 2. Code fences containing both marker styles

This body used to produce three parsed blocks after applying the editor.

````text
```
~~~~
after
````

[The shared writer](../../src/ProMarkdown/Services/MarkdownSourceEditing.cs#L121) keeps the three-backtick default. When the body contains three backticks in a row, it chooses at least four tildes and exceeds every leading tilde run after indentation. Five tildes preserve this example. [TextMate](../../src/ProMarkdown.Plugin.TextMate/TextMateMarkdownPlugin.cs#L724) and [Mermaid](../../src/ProMarkdown.Plugin.Mermaid/MermaidMarkdownPlugin.cs#L405) use the same implementation through [MarkdownCodeBlockRendering.BuildCodeFence](../../src/ProMarkdown/Services/MarkdownCodeBlockRendering.cs#L139).

If the body contains no run of four tildes, the writer can return four tildes without scanning individual lines. In [Fences.lean](Fences.lean), `tildeWidth_eq_resolve` proves that this shortcut always gives the same width as the full scan. `chosen_fence_safe` checks both marker choices against every normalized body line. `resolve_spec` proves that the growing delimiter has the smallest width satisfying its lower bounds.

When four tildes occur, the writer scans from the start of the first candidate line through the last tilde. Keeping the line prefix lets it distinguish an inline sequence from a possible closing fence. `scan_window` proves that discarding earlier lines without four consecutive tildes and later lines without tildes preserves the width. `last_tilde` proves that omitting the rest of the final line preserves its leading run.

The model assumes normalized lines and a common interpretation of indentation. Language parsing, Unicode whitespace differences and memory limits remain outside the proof. [MarkdownCodeFenceTests](../../tests/ProMarkdown.Tests/MarkdownCodeFenceTests.cs) covers the scan boundaries, Mermaid line endings, language separators and allocation-free normalization of an already normalized hint. It also invokes Apply in all three editors and checks that the parsed result is a single block with the expected language and complete body.

### 3. Hits retained across parses

A cached hit on `old` previously started an edit for `[0, 3)` after loading `new text`, whose paragraph spans `[0, 8)`. The control could report an active session without displaying an editor.

[TryBeginEdit](../../src/ProMarkdown/Controls/MarkdownTextBlock.cs#L979) checks the current parse instance and displayed source before and after resolving the target. An old hit is rejected even if the source text later becomes identical. A fresh hit works. The second check handles document changes from plugin code during resolution.

[The editor model](Source.lean#L198) assumes editing is enabled, the render is ready and the default resolver has one candidate. `accepted_source`, `stale_parse_rejected` and `fresh_hit_accepted` cover the source and parse checks.

### 4. Oversized source spans

On `ab`, a span starting at 1 with length `int.MaxValue` still slices to `b`. Writing the slice back now preserves `ab`, replacing it with `X` produces `aX` and removing it yields `a`. The regression test supplies the oversized range through a custom parser.

[MarkdownSourceSpan](../../src/ProMarkdown/Services/MarkdownRenderContracts.cs#L480) adds the coordinates in 64 bits. Both public endpoints retain their `int` type and saturate at `int.MaxValue`. `Contains` compares against the full sum, including when a position equal to `int.MaxValue` belongs to the abstract range.

[The span model](Source.lean#L14) uses UTF-16 code units. `wide_arithmetic` and `endpoints_fit` check representability. `clip_eq` proves that clamping the public endpoint to the document is equivalent to adding only the available length. `replace_slice` now covers every span for documents of at most `int.MaxValue` units, including spans whose endpoint exceeds that limit.

## Additional properties

- [Block insertion](Source.lean#L105) selects the complete normalized insertion, including an empty insertion, when a nonempty target starts at or before the document end and the resulting strings fit in .NET.
- [Task updates](Source.lean#L157) preserve length and every other code unit. The last write determines the marker. The model starts after metadata lookup at a fixed offset and excludes AST-to-checkbox association.
- [Render activity](RenderActivity.lean) requests completion at most once and exactly when the pending count reaches zero. The model covers lock-serialized operations without counter overflow. Disposal prevents new dispatch requests. A previously requested callback can still run.

## Reproduce

From this directory, use Lean 4.24.0 or Elan with the [toolchain pin](lean-toolchain). Only the standard library is needed.

```sh
lean -DwarningAsError=true Source.lean
lean -DwarningAsError=true Fences.lean
lean -DwarningAsError=true RenderActivity.lean
```

An audit with `#print axioms` on all 36 theorems found only `propext`, `Quot.sound` and `Classical.choice` across the set. There are no proof placeholders or custom axioms.

From the repository root in PowerShell, run the regular suite and the optional replay separately.

```powershell
dotnet build ProMarkdown.slnx --configuration Release
dotnet test --solution ProMarkdown.slnx --configuration Release --no-build

$targets = (Resolve-Path 'verification/lean/Replay.targets').Path
dotnet test --project tests/ProMarkdown.Tests/ProMarkdown.Tests.csproj `
    --configuration LeanReplay --no-restore `
    "-p:CustomAfterMicrosoftCommonTargets=$targets" `
    --filter-class ProMarkdown.Tests.LeanReplay
```

[Replay.targets](Replay.targets) includes [Replay.cs](Replay.cs) only for the explicit invocation. These supplemental checks cover 400 span combinations and 32 block insertions per framework, task markers, completion and disposal, and fence widths. All four original reproductions now belong to the regular test suite and assert the corrected behavior.
