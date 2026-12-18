import Std

/- MarkdownRenderContracts.cs and MarkdownSourceEditing.cs.
   .NET offsets index UTF-16 code units, including individual surrogate halves. -/
namespace ProMarkdown

abbrev Text := List UInt16

structure Span where
  start : Int
  count : Int
  deriving DecidableEq

abbrev Span.empty (s : Span) : Prop := s.start < 0 ∨ s.count ≤ 0

-- The control widens both operands before adding. The inclusive end is
-- computed from the wide value too, before either public endpoint is capped.
def Span.limit (s : Span) : Int := s.start + s.count

def Span.stop (s : Span) : Int :=
  if s.count > 0 then min s.limit 2147483647 else s.start

def Span.inclusiveEnd (s : Span) : Int :=
  if s.count > 0 then min (s.limit - 1) 2147483647 else s.start

def Span.contains (s : Span) (p : Int) : Bool :=
  decide (¬s.empty ∧ s.start ≤ p ∧ p < s.limit)

def Span.slice (s : Span) (doc : Text) : Text :=
  if s.empty then [] else (doc.drop s.start.toNat).take s.count.toNat

def Span.replace (s : Span) (doc value : Text) : Text :=
  if s.empty then doc else
    let a := min s.start.toNat doc.length
    let b := min (max a s.stop.toNat) doc.length
    doc.take a ++ value ++ doc.drop b

abbrev fitsInt (x : Int) : Prop := -2147483648 ≤ x ∧ x ≤ 2147483647

theorem wide_arithmetic (s : Span) (a : fitsInt s.start) (b : fitsInt s.count) :
    (Int64.ofInt s.limit).toInt = s.limit ∧
    (Int64.ofInt (s.limit - 1)).toInt = s.limit - 1 := by
  unfold Span.limit
  unfold fitsInt at *
  constructor <;> apply Int64.toInt_ofInt_of_le <;> omega

theorem endpoints_fit (s : Span) (a : fitsInt s.start) :
    fitsInt s.stop ∧ fitsInt s.inclusiveEnd := by
  unfold fitsInt at *
  unfold Span.stop Span.inclusiveEnd Span.limit
  split <;> omega

theorem contains_iff (s : Span) (p : Int) :
    s.contains p = true ↔ 0 ≤ s.start ∧ s.start ≤ p ∧ p - s.start < s.count := by
  rw [Span.contains, decide_eq_true_eq]
  unfold Span.empty Span.limit
  omega

-- Clamping the capped endpoint to a .NET document is equivalent to adding
-- only the count available after the clipped start. No bound on start + count.
theorem clip_eq (s : Span) (n : Nat) (valid : ¬s.empty) (fits : n ≤ 2147483647) :
    let a := min s.start.toNat n
    min (max a s.stop.toNat) n = a + min s.count.toNat (n - a) := by
  unfold Span.empty at valid
  rw [Span.stop, if_pos (by omega)]
  unfold Span.limit
  dsimp only
  omega

theorem replace_eq (s : Span) (doc value : Text) (valid : ¬s.empty)
    (fits : doc.length ≤ 2147483647) :
    s.replace doc value = doc.take s.start.toNat ++ value ++
      doc.drop (s.start.toNat + s.count.toNat) := by
  simp only [Span.replace, if_neg valid, clip_eq s doc.length valid fits]
  rcases Nat.le_total s.start.toNat doc.length with a | a
  · rw [Nat.min_eq_left a]
    rcases Nat.le_total s.count.toNat (doc.length - s.start.toNat) with b | b
    · rw [Nat.min_eq_left b]
    · rw [Nat.min_eq_right b, List.drop_eq_nil_of_le (by omega),
          List.drop_eq_nil_of_le (by omega)]
  · simp [Nat.min_eq_right a, List.take_of_length_le a,
      List.drop_eq_nil_of_le (by omega : doc.length ≤ s.start.toNat + s.count.toNat)]

theorem replace_slice (s : Span) (doc : Text) (fits : doc.length ≤ 2147483647) :
    s.replace doc (s.slice doc) = doc := by
  by_cases h : s.empty
  · rw [Span.replace, if_pos h]
  · rw [replace_eq s _ _ h fits, Span.slice, if_neg h, ← List.take_add, List.take_append_drop]

theorem replace_length (s : Span) (doc value : Text) (valid : ¬s.empty)
    (fits : doc.length ≤ 2147483647) :
    (s.replace doc value).length = doc.length - (s.slice doc).length + value.length := by
  rw [replace_eq s _ _ valid fits, Span.slice, if_neg valid]
  simp only [List.length_take, List.length_drop, List.length_append]
  omega

theorem oversized_span :
    let s : Span := ⟨1, 2147483647⟩
    let doc : Text := [97, 98]
    s.stop = 2147483647 ∧ s.inclusiveEnd = 2147483647 ∧ s.contains 1 = true ∧
    s.contains 2147483647 = true ∧ s.slice doc = [98] ∧
    s.replace doc (s.slice doc) = doc ∧ s.replace doc [] = [97] := by
  decide

namespace Block

structure Insertion where
  value : Text
  offset : Nat
  count : Nat

-- BuildBlockInsertionReplacement takes these branches after NormalizeBlockText.
def insert (current added : Text) (before : Bool) : Insertion :=
  if added = [] then ⟨current, 0, 0⟩
  else if current = [] then ⟨added, 0, added.length⟩
  else if before then ⟨added ++ [10, 10] ++ current, 0, added.length⟩
  else ⟨current ++ [10, 10] ++ added, current.length + 2, added.length⟩

theorem reveal (current added : Text) (before : Bool) :
    let b := insert current added before
    b.offset + b.count ≤ b.value.length ∧
      (b.value.drop b.offset).take b.count = added := by
  unfold insert
  split
  · subst added
    simp
  split
  · simp
  split
  · simp
  · have len : (current ++ [10, 10]).length = current.length + 2 := by simp
    exact ⟨by simp only [List.length_append, List.length_cons, List.length_nil]; omega,
      by rw [List.drop_left' len, List.take_length]⟩

-- The relative range still selects the insertion after splicing into the document.
theorem reveal_in_document (s : Span) (doc current added : Text) (before : Bool)
    (valid : ¬s.empty) (fits : doc.length ≤ 2147483647)
    (inside : s.start.toNat ≤ doc.length) :
    let b := insert current added before
    let updated := s.replace doc b.value
    let offset := s.start.toNat + b.offset
    offset + b.count ≤ updated.length ∧
      (updated.drop offset).take b.count = added := by
  obtain ⟨bound, text⟩ := reveal current added before
  have len : (doc.take s.start.toNat).length = s.start.toNat := by
    rw [List.length_take, Nat.min_eq_left inside]
  dsimp only
  rw [replace_eq s _ _ valid fits, List.append_assoc]
  constructor
  · simp only [List.length_append, len]
    omega
  · rw [← List.drop_drop, List.drop_left' len, List.drop_append_of_le_length (by omega),
        List.take_append_of_le_length (by rw [List.length_drop]; omega), text]

end Block

namespace Task

-- TryCreateToggleRequest after metadata lookup. A negative offset fails
-- the unsigned bounds check before it reaches this nonnegative model.
abbrev marker (doc : Text) (i : Nat) : Prop :=
  0 < i ∧ i + 1 < doc.length ∧ doc[i-1]? = some 91 ∧ doc[i+1]? = some 93 ∧
    (doc[i]? = some 32 ∨ doc[i]? = some 120 ∨ doc[i]? = some 88)

def glyph (checked : Bool) : UInt16 := if checked then 120 else 32

def request (doc : Text) (i : Nat) (checked : Bool) : Option Text :=
  if marker doc i then some (doc.take i ++ [glyph checked] ++ doc.drop (i+1)) else none

theorem write (doc : Text) (i : Nat) (checked : Bool) (h : marker doc i) :
    request doc i checked = some (doc.set i (glyph checked)) := by
  rw [request, if_pos h, List.set_eq_take_append_cons_drop, if_pos (by have := h.2.1; omega)]
  simp

theorem locality (doc updated : Text) (i : Nat) (checked : Bool)
    (ok : request doc i checked = some updated) :
    updated.length = doc.length ∧ updated[i]? = some (glyph checked) ∧
      ∀ j, i ≠ j → updated[j]? = doc[j]? := by
  by_cases h : marker doc i
  · rw [write _ _ _ h, Option.some.injEq] at ok
    subst updated
    exact ⟨List.length_set, List.getElem?_set_self (by have := h.2.1; omega),
      fun _ ne => List.getElem?_set_ne ne⟩
  · simp [request, h] at ok

theorem last_write_wins (doc : Text) (i : Nat) (first last : Bool) (h : marker doc i) :
    (request doc i first).bind (fun d => request d i last) = request doc i last := by
  have valid : marker (doc.set i (glyph first)) i := by
    obtain ⟨positive, bound, left, right, _⟩ := h
    unfold marker
    rw [List.length_set, List.getElem?_set_ne (by omega : i ≠ i-1),
        List.getElem?_set_ne (by omega : i ≠ i+1), List.getElem?_set_self (by omega)]
    exact ⟨positive, bound, left, right, by cases first <;> decide⟩
  rw [write _ _ first h, Option.bind_some, write _ _ last valid, write _ _ last h, List.set_set]

end Task

namespace Editor

-- Object identities are abstract names. Editing is enabled, the render is
-- ready and the resolver has one candidate. A plugin may reuse its session.
structure Session where
  id : Nat
  span : Span
  deriving DecidableEq

structure State where
  doc : Text
  parseId : Nat
  renderId : Nat
  active : Option Session
  deriving DecidableEq

structure Hit where
  parseId : Nat
  original : Text
  parsed : Text

abbrev currentHit (s : State) (hit : Hit) : Prop :=
  hit.parseId = s.parseId ∧ hit.original = s.doc

-- TryBeginEdit checks again after the default resolver calls plugin code.
def resolve (before after : State) (hit : Hit) (candidate : Session) : Option Session :=
  if currentHit before hit ∧ hit.original = hit.parsed ∧ ¬candidate.span.empty ∧
      currentHit after hit then some candidate else none

theorem accepted_source (before after : State) (hit : Hit) (candidate : Session)
    (accepted : resolve before after hit candidate = some candidate) :
    hit.parseId = before.parseId ∧ hit.parseId = after.parseId ∧
    hit.original = before.doc ∧ hit.parsed = after.doc ∧ ¬candidate.span.empty := by
  unfold resolve at accepted
  split at accepted
  · rename_i h
    obtain ⟨⟨p, d⟩, same, valid, q, e⟩ := h
    exact ⟨p, q, d, same.symm.trans e, valid⟩
  · contradiction

theorem stale_parse_rejected (before after : State) (hit : Hit) (candidate : Session)
    (stale : hit.parseId ≠ before.parseId ∨ hit.parseId ≠ after.parseId) :
    resolve before after hit candidate = none := by
  rcases stale with h | h <;> simp [resolve, currentHit, h]

theorem fresh_hit_accepted (s : State) (candidate : Session) (valid : ¬candidate.span.empty) :
    resolve s s ⟨s.parseId, s.doc, s.doc⟩ candidate = some candidate := by
  simp [resolve, currentHit, valid]

-- The cancel delegate passes its captured session as the caller. Commit,
-- insert and remove also check the session supplied by the renderer.
def dispatch (s : State) (render : Nat) (captured caller : Session)
    (action : State → State) : State :=
  if caller = captured ∧ s.active = some captured ∧ render = s.renderId
  then action s else s

theorem canceled_ignores_actions (s : State) (render : Nat) (captured caller : Session)
    (action : State → State) (inactive : s.active = none) :
    dispatch s render captured caller action = s := by
  simp [dispatch, inactive]

theorem old_render_ignored (s : State) (render : Nat) (captured caller : Session)
    (action : State → State) (stale : render ≠ s.renderId) :
    dispatch s render captured caller action = s := by
  simp [dispatch, stale]

theorem wrong_session_ignored (s : State) (render : Nat) (captured caller : Session)
    (action : State → State) (wrong : s.active ≠ some captured ∨ caller ≠ captured) :
    dispatch s render captured caller action = s := by
  rcases wrong with h | h <;> simp [dispatch, h]

theorem current_action_runs (s : State) (caller : Session) (action : State → State)
    (active : s.active = some caller) :
    dispatch s s.renderId caller caller action = action s := by
  simp [dispatch, active]

-- Same concrete documents as the headless regression tests. ASCII occupies
-- one UTF-16 code unit per character in these examples.
private def ascii (s : String) : Text := s.toList.map (fun c => c.val.toUInt16)

theorem delayed_commit_ignored :
    let caller : Session := ⟨1, ⟨0, 3⟩⟩
    let refreshed : State := ⟨ascii "new text", 2, 2, none⟩
    let commit := fun (s : State) => {s with doc := caller.span.replace s.doc (ascii "late"), active := none}
    dispatch refreshed 1 caller caller commit = refreshed := by
  decide

theorem cached_hit_rejected :
    let current : State := ⟨ascii "new text", 2, 2, none⟩
    let cached : Hit := ⟨1, ascii "old", ascii "old"⟩
    resolve current current cached ⟨1, ⟨0, 3⟩⟩ = none := by
  decide

end Editor
end ProMarkdown
