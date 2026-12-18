import Std

/- MarkdownRenderActivity.cs. Each event denotes one critical section under
   _gate. A release is a call to Complete, including the first Dispose of a
   real lease. We count requests to Dispatch, independently of UI scheduling. -/
namespace ProMarkdown.RenderActivity

inductive Event where
  | startWork
  | release
  | dispose

structure State where
  pending : Nat := 1
  completed : Bool := false
  disposed : Bool := false
  dispatches : Nat := 0

def step (s : State) : Event → State
  | .dispose => {s with disposed := true}
  | .startWork =>
    if s.completed || s.disposed then s else {s with pending := s.pending + 1}
  | .release =>
    if s.completed || s.disposed then s else
      let n := s.pending - 1
      if n = 0 then {s with pending := n, completed := true, dispatches := s.dispatches + 1}
      else {s with pending := n}

def consistent (s : State) : Prop :=
  (s.pending = 0 ↔ s.completed = true) ∧
  s.dispatches = (if s.completed then 1 else 0)

theorem step_preserves (s : State) (e : Event) (h : consistent s) :
    consistent (step s e) := by
  cases e with
  | dispose => exact h
  | startWork =>
    simp only [step]
    split
    · exact h
    · simp_all [consistent]
  | release =>
    simp only [step]
    split
    · exact h
    · split <;> simp_all [consistent]

theorem invariant (events : List Event) :
    consistent (events.foldl step {}) := by
  suffices ∀ s, consistent s → consistent (events.foldl step s) from this {} (by simp [consistent])
  induction events with
  | nil => exact fun _ h => h
  | cons e _ ih => exact fun s h => ih (step s e) (step_preserves s e h)

theorem dispatch_once (events : List Event) :
    let s := events.foldl step {}
    s.dispatches ≤ 1 ∧ (s.dispatches = 1 ↔ s.pending = 0) := by
  generalize hs : events.foldl step {} = s
  have h := invariant events
  rw [hs] at h
  cases hc : s.completed <;> simp_all [consistent]

theorem disposed_absorbs (s : State) (events : List Event) :
    events.foldl step (step s .dispose) = step s .dispose := by
  induction events with
  | nil => rfl
  | cons e _ ih =>
    have inert : step (step s .dispose) e = step s .dispose := by
      cases e <;> simp [step]
    rw [List.foldl_cons, inert, ih]

end ProMarkdown.RenderActivity
