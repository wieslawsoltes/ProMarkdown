import Std

namespace ProMarkdown.Fences

-- A run can occur anywhere in a normalized line, including after indentation.
def hasRun (marker : Char) (width : Nat) : List Char → Bool
  | [] => false
  | c :: tail =>
    decide (width ≤ ((c :: tail).takeWhile (· == marker)).length) || hasRun marker width tail

-- The same width update is used by the code, figure and container writers.
def grow (width run : Nat) : Nat :=
  if run ≥ width then run + 1 else width

def resolve (preferred : Nat) (runs : List Nat) : Nat :=
  runs.foldl grow (max preferred 3)

theorem fold_le_iff (runs : List Nat) (initial bound : Nat) :
    runs.foldl grow initial ≤ bound ↔
      initial ≤ bound ∧ ∀ r ∈ runs, r < bound := by
  induction runs generalizing initial with
  | nil => simp
  | cons r rs ih =>
    rw [List.foldl_cons, ih, List.forall_mem_cons]
    rw [← and_assoc]
    have step : grow initial r ≤ bound ↔ initial ≤ bound ∧ r < bound := by
      unfold grow
      split <;> omega
    rw [step]

-- The resulting width clears every run, and is the smallest such width
-- respecting both lower bounds. This also applies to backtick and tilde runs.
theorem resolve_spec (preferred : Nat) (runs : List Nat) :
    let w := resolve preferred runs
    3 ≤ w ∧ preferred ≤ w ∧ (∀ r ∈ runs, r < w) ∧
      ∀ b, 3 ≤ b → preferred ≤ b → (∀ r ∈ runs, r < b) → w ≤ b := by
  have h := (fold_le_iff runs (max preferred 3) (resolve preferred runs)).mp (Nat.le_refl _)
  exact ⟨by omega, by omega, h.2, fun b hb hp hr =>
    (fold_le_iff runs _ b).mpr ⟨by omega, hr⟩⟩

def runLength (marker : Char) (line : String) : Nat :=
  ((line.toList.dropWhile Char.isWhitespace).takeWhile (· == marker)).length

theorem no_body_run (lines : List String) (marker : Char) (preferred : Nat) :
    ∀ line ∈ lines, runLength marker line <
      resolve preferred (lines.map (runLength marker)) := by
  intro line h
  exact (resolve_spec preferred _).2.2.1 _ (List.mem_map.mpr ⟨line, h, rfl⟩)

private theorem run_after_indent (cs : List Char) (marker : Char) (width : Nat)
    (positive : 0 < width)
    (h : width ≤ ((cs.dropWhile Char.isWhitespace).takeWhile (· == marker)).length) :
    hasRun marker width cs = true := by
  induction cs with
  | nil => simp at h; omega
  | cons c cs ih =>
    rw [hasRun, Bool.or_eq_true]
    by_cases ws : c.isWhitespace = true
    · rw [List.dropWhile_cons_of_pos ws] at h
      exact Or.inr (ih h)
    · rw [List.dropWhile_cons_of_neg ws] at h
      exact Or.inl (decide_eq_true h)

def containsRun (lines : List String) (marker : Char) (width : Nat) : Bool :=
  lines.any (fun line => hasRun marker width line.toList)

private theorem absent_bounds_runs (lines : List String) (marker : Char) (width : Nat)
    (positive : 0 < width) (absent : ¬containsRun lines marker width = true) :
    ∀ line ∈ lines, runLength marker line < width := by
  intro line member
  apply Nat.lt_of_not_ge
  intro long
  exact absent (List.any_eq_true.mpr ⟨line, member, run_after_indent _ _ _ positive long⟩)

-- Skip the per-line width calculation when four consecutive tildes are absent.
def tildeWidth (lines : List String) : Nat :=
  if containsRun lines '~' 4 then resolve 4 (lines.map (runLength '~')) else 4

theorem tildeWidth_eq_resolve (lines : List String) :
    tildeWidth lines = resolve 4 (lines.map (runLength '~')) := by
  unfold tildeWidth
  split
  · rfl
  · rename_i absent
    have bounds := absent_bounds_runs lines '~' 4 (by decide) absent
    obtain ⟨_, lower, _, minimal⟩ := resolve_spec 4 (lines.map (runLength '~'))
    exact Nat.le_antisymm lower
      (minimal 4 (by decide) (by decide) (List.forall_mem_map.mpr bounds))

-- The scan starts on the first possible closing line and ends on the last
-- line with a tilde. Runs in the skipped lines cannot raise the initial width.
theorem scan_window (before window after : List String)
    (first : ¬containsRun before '~' 4 = true)
    (last : ¬containsRun after '~' 1 = true) :
    tildeWidth (before ++ window ++ after) = tildeWidth window := by
  suffices same : ∀ bound, tildeWidth (before ++ window ++ after) ≤ bound ↔
      tildeWidth window ≤ bound from
    Nat.le_antisymm ((same _).mpr (Nat.le_refl _)) ((same _).mp (Nat.le_refl _))
  intro bound
  simp only [tildeWidth_eq_resolve, resolve, fold_le_iff,
    List.forall_mem_map, List.forall_mem_append]
  constructor
  · rintro ⟨lower, ⟨_, middle⟩, _⟩
    exact ⟨lower, middle⟩
  · rintro ⟨lower, middle⟩
    refine ⟨lower, ⟨?_, middle⟩, ?_⟩
    · intro line member
      have := absent_bounds_runs before '~' 4 (by decide) first line member
      omega
    · intro line member
      have := absent_bounds_runs after '~' 1 (by decide) last line member
      omega

-- Nothing beyond the final tilde can extend the line's leading tilde run.
theorem last_tilde (initial rest : List Char) (last : '~' ∉ rest) :
    runLength '~' (String.mk (initial ++ '~' :: rest)) =
      runLength '~' (String.mk (initial ++ ['~'])) := by
  have stop : rest.takeWhile (· == '~') = [] := by
    cases rest with
    | nil => rfl
    | cons c cs =>
      apply List.takeWhile_cons_of_neg
      simp only [List.mem_cons, not_or] at last
      simpa using Ne.symm last.1
  simp [runLength, List.dropWhile_append]
  split <;> simp [List.takeWhile_append, stop]

def choose (lines : List String) : Char × Nat :=
  if containsRun lines '`' 3 then ('~', tildeWidth lines) else ('`', 3)

theorem chosen_fence_safe (lines : List String) :
    let fence := choose lines
    3 ≤ fence.2 ∧ ∀ line ∈ lines, runLength fence.1 line < fence.2 := by
  unfold choose
  rw [tildeWidth_eq_resolve]
  split
  · exact ⟨(resolve_spec 4 _).1, no_body_run lines '~' 4⟩
  · rename_i absent
    exact ⟨by decide, absent_bounds_runs lines '`' 3 (by decide) absent⟩

theorem mixed_fence :
    choose ["```", "~~~~", "after"] = ('~', 5) := by decide

end ProMarkdown.Fences
