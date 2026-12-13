---------------------------- MODULE AgentBudget ----------------------------
(***************************************************************************)
(* Budget reservation of BackWave Agents (agents-0008, ADR 0063, issue     *)
(* 0338), at the grain of one row lock or one statement, before any        *)
(* adapter implements it.                                                  *)
(*                                                                         *)
(* A budget works like a Concurrency Limit: Reserve locks every matched    *)
(* budget anchor row in sorted key order, sums the live reservations under *)
(* the locks, checks every Hard line (consumed + live bounds + bound <=     *)
(* limit), checks the owning attempt is live (state Leased, same attempt,  *)
(* lease not expired; a plain read), and inserts the lines, all or         *)
(* nothing. Settle is a once-only state CAS that adds the actual to        *)
(* consumed; a settle of a reclaimed reservation adds actual - bound.      *)
(* Release marks a reservation that was never dispatched. A sweeper        *)
(* charges the reservation of a dead attempt at its full bound.            *)
(*                                                                         *)
(* Scope: two Hard budgets, bA (the ancestor run's budget) and bC (the     *)
(* child run's own budget), two slots, J1 in the child run (draws from bA  *)
(* and bC) and J2 in the ancestor run (draws from bA), two workers, one    *)
(* sweeper, lease lapse and expiry, claim, and the operator requeue that   *)
(* resets attempt to 0. Each attempt makes one governed call with bound 1  *)
(* and an actual of 0 or 1, so every caller bound holds.                   *)
(*                                                                         *)
(* Every row lock is exclusive: Postgres FOR UPDATE, SQL Server UPDLOCK,   *)
(* Oracle FOR UPDATE. Settle, Release, and the reclaim lock the budget     *)
(* rows in the same sorted order, then the reservation row. Writes apply   *)
(* at commit, so a plain read sees only committed rows.                    *)
(*                                                                         *)
(* A reservation id is minted per call. The model names it                 *)
(* <<slot, life, attempt>>, where life counts requeues. The store keeps    *)
(* only slot and attempt, so the sweeper and the live check cannot tell    *)
(* two lives apart.                                                        *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, Sequences, TLC

CONSTANTS Mutants, MaxAttempts, MaxLives, LimitA, LimitC, Workers, Slots

ASSUME Mutants \subseteq {"UnsortedLocks", "NoLiveCheck", "SumBeforeLock", "SettleNoCas",
                          "ReclaimNeedsExpiredLease"}
ASSUME MaxAttempts \in 1..3 /\ MaxLives \in 1..2 /\ Cardinality(Workers) = 2
ASSUME "J1" \in Slots /\ Slots \subseteq {"J1", "J2"}

Has(m) == m \in Mutants
None == "none"
Bound == 1
Budgets == {"bA", "bC"}
Sorted == <<"bA", "bC">>
Limit(b) == IF b = "bA" THEN LimitA ELSE LimitC
Matched(j) == IF j = "J1" THEN {"bA", "bC"} ELSE {"bA"}
\* A budget row is keyed <<b>>, so that every row key is a tuple.
SortedFor(j) == LET s == SelectSeq(Sorted, LAMBDA b : b \in Matched(j)) IN [i \in 1..Len(s) |-> <<s[i]>>]
LockOrder(j) == LET s == SortedFor(j) IN
                IF Has("UnsortedLocks") /\ j = "J1" THEN <<s[2], s[1]>> ELSE s
ResIds == {<<j, l, a>> : j \in Slots, l \in 0..(MaxLives - 1), a \in 1..MaxAttempts}
Rows == {<<b>> : b \in Budgets} \cup ResIds
Sweeper == "sw"
Sessions == Workers \cup {Sweeper}

NoWant == None
Idle == [pc |-> "idle", r |-> None, todo |-> <<>>, want |-> NoWant, act |-> 0, ok |-> FALSE]

VARIABLES
    job,        \* jobs rows: st, att, lapsed; life is a ghost requeue count
    res,        \* reservation rows: st, act; charged is a ghost
    consumed,   \* agent_budgets.consumed
    locks,      \* row -> holding session or None
    sess,
    badReserve  \* history: a reservation was inserted for an attempt that was not the live one

vars == <<job, res, consumed, locks, sess, badReserve>>

Slot(r) == r[1]
Life(r) == r[2]
Att(r) == r[3]
\* What the store can see: the attempt number holds a live lease.
DBLive(j, a) == job[j].st = "Leased" /\ job[j].att = a /\ ~job[j].lapsed
DBDead(r) == IF Has("ReclaimNeedsExpiredLease")
             THEN job[Slot(r)].st = "Leased" /\ job[Slot(r)].att = Att(r) /\ job[Slot(r)].lapsed
             ELSE ~DBLive(Slot(r), Att(r))
\* The truth, which also knows the life.
TrulyLive(r) == DBLive(Slot(r), Att(r)) /\ job[Slot(r)].life = Life(r)
LiveBound(b) == Bound * Cardinality({r \in ResIds : res[r].st = "Reserved" /\ b \in Matched(Slot(r))})
Fits(j) == \A b \in Matched(j) : consumed[b] + LiveBound(b) + Bound <= Limit(b)

Covered(s, row) == locks[row] = s
Go(s, rec) == /\ sess' = [sess EXCEPT ![s] = rec]
              /\ UNCHANGED locks
Ask(s, rec, row) == IF Covered(s, row) THEN Go(s, rec)
                    ELSE /\ sess' = [sess EXCEPT ![s] = [rec EXCEPT !.pc = "acq", !.want = <<row, rec.pc>>]]
                         /\ UNCHANGED locks
Finish(s, rec) == /\ locks' = [row \in Rows |-> IF locks[row] = s THEN None ELSE locks[row]]
                  /\ sess' = [sess EXCEPT ![s] = rec]

Acquire(s) ==
    /\ sess[s].pc = "acq"
    /\ locks[sess[s].want[1]] = None
    /\ locks' = [locks EXCEPT ![sess[s].want[1]] = s]
    /\ sess' = [sess EXCEPT ![s].pc = sess[s].want[2], ![s].want = NoWant]
    /\ UNCHANGED <<job, res, consumed, badReserve>>

Init ==
    /\ job = [j \in Slots |-> [st |-> "Scheduled", att |-> 0, lapsed |-> FALSE, life |-> 0]]
    /\ res = [r \in ResIds |-> [st |-> None, act |-> 0, charged |-> 0]]
    /\ consumed = [b \in Budgets |-> 0]
    /\ locks = [row \in Rows |-> None]
    /\ sess = [s \in Sessions |-> Idle]
    /\ badReserve = FALSE

-----------------------------------------------------------------------------
(* Jobs: claim, lapse, expiry, the fenced outcome, requeue. Each is one
   statement on the job row, which no budget transaction locks. *)

Claim(s, j) ==
    /\ s \in Workers /\ sess[s].pc = "idle"
    /\ job[j].st = "Scheduled" /\ job[j].att < MaxAttempts
    /\ job' = [job EXCEPT ![j].st = "Leased", ![j].att = @ + 1, ![j].lapsed = FALSE]
    /\ sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.pc = "reserve", !.r = <<j, job[j].life, job[j].att + 1>>]]
    /\ UNCHANGED <<res, consumed, locks, badReserve>>

Lapse(j) ==
    /\ job[j].st = "Leased" /\ ~job[j].lapsed
    /\ job' = [job EXCEPT ![j].lapsed = TRUE]
    /\ UNCHANGED <<res, consumed, locks, sess, badReserve>>

Expire(j) ==
    /\ job[j].st = "Leased" /\ job[j].lapsed
    /\ job' = [job EXCEPT ![j].st = IF job[j].att < MaxAttempts THEN "Scheduled" ELSE "DeadLettered",
                          ![j].lapsed = FALSE]
    /\ UNCHANGED <<res, consumed, locks, sess, badReserve>>

\* RequeueAsync (PostgresJobStore.cs:1782-1815): DeadLettered to Scheduled, attempt 0.
\* Issue 0327 refuses it for an agent slot; MaxLives = 1 models that refusal.
Requeue(j) ==
    /\ job[j].st = "DeadLettered" /\ job[j].life < MaxLives - 1
    /\ job' = [job EXCEPT ![j].st = "Scheduled", ![j].att = 0, ![j].life = @ + 1]
    /\ UNCHANGED <<res, consumed, locks, sess, badReserve>>

Outcome(s) ==
    /\ sess[s].pc = "outcome"
    /\ LET r == sess[s].r IN
         job' = IF TrulyLive(r) THEN [job EXCEPT ![Slot(r)].st = "Succeeded"] ELSE job
    /\ sess' = [sess EXCEPT ![s] = Idle]
    /\ UNCHANGED <<res, consumed, locks, badReserve>>

\* A worker dies between transactions; a zombie keeps running instead.
Crash(s) ==
    /\ s \in Workers /\ sess[s].pc \in {"reserve", "dispatch", "settle", "release", "outcome"}
    /\ sess' = [sess EXCEPT ![s] = Idle]
    /\ UNCHANGED <<job, res, consumed, locks, badReserve>>

-----------------------------------------------------------------------------
(* Reserve (agents-0008, issue 0330 item 2), in one transaction. *)

ReserveBegin(s) ==
    /\ sess[s].pc = "reserve"
    /\ LET j == Slot(sess[s].r) IN
         Go(s, [sess[s] EXCEPT !.pc = "r_lock", !.todo = LockOrder(j), !.ok = Has("SumBeforeLock") /\ Fits(j)])
    /\ UNCHANGED <<job, res, consumed, badReserve>>

ReserveLock(s) ==
    /\ sess[s].pc = "r_lock"
    /\ IF sess[s].todo = <<>>
       THEN Go(s, [sess[s] EXCEPT !.pc = "r_check"])
       ELSE Ask(s, [sess[s] EXCEPT !.todo = Tail(sess[s].todo)], Head(sess[s].todo))
    /\ UNCHANGED <<job, res, consumed, badReserve>>

ReserveCheck(s) ==
    /\ sess[s].pc = "r_check"
    /\ LET r == sess[s].r
           live == DBLive(Slot(r), Att(r))
           fits == IF Has("SumBeforeLock") THEN sess[s].ok ELSE Fits(Slot(r))
       IN CASE ~live /\ ~Has("NoLiveCheck") ->
                 /\ Finish(s, Idle)  \* AttemptNotLive
                 /\ UNCHANGED <<res, badReserve>>
            [] ~fits ->
                 /\ Finish(s, [sess[s] EXCEPT !.pc = "outcome"])  \* Denied
                 /\ UNCHANGED <<res, badReserve>>
            [] OTHER ->
                 /\ res' = [res EXCEPT ![r].st = "Reserved"]
                 /\ badReserve' = (badReserve \/ ~TrulyLive(r))
                 /\ Finish(s, [sess[s] EXCEPT !.pc = "dispatch"])
    /\ UNCHANGED <<job, consumed>>

\* Dispatch with the action id as idempotency key, or decide not to call.
Dispatch(s) ==
    /\ sess[s].pc = "dispatch"
    /\ \/ \E act \in 0..Bound : sess' = [sess EXCEPT ![s].pc = "settle", ![s].act = act]
       \/ sess' = [sess EXCEPT ![s].pc = "release"]
    /\ UNCHANGED <<job, res, consumed, locks, badReserve>>

(* Settle and Release: lock the budget rows in sorted order, then the
   reservation row, then the once-only CAS on its state. *)
CloseBegin(s) ==
    /\ sess[s].pc \in {"settle", "release"}
    /\ Go(s, [sess[s] EXCEPT !.pc = IF sess[s].pc = "settle" THEN "s_lock" ELSE "l_lock",
                             !.todo = SortedFor(Slot(sess[s].r)) \o <<sess[s].r>>])
    /\ UNCHANGED <<job, res, consumed, badReserve>>

CloseLock(s) ==
    /\ sess[s].pc \in {"s_lock", "l_lock"}
    /\ IF sess[s].todo = <<>>
       THEN Go(s, [sess[s] EXCEPT !.pc = IF sess[s].pc = "s_lock" THEN "s_commit" ELSE "l_commit"])
       ELSE Ask(s, [sess[s] EXCEPT !.todo = Tail(sess[s].todo)], Head(sess[s].todo))
    /\ UNCHANGED <<job, res, consumed, badReserve>>

Charge(r, amount) ==
    /\ consumed' = [b \in Budgets |-> IF b \in Matched(Slot(r)) THEN consumed[b] + amount ELSE consumed[b]]

SettleCommit(s) ==
    /\ sess[s].pc = "s_commit"
    /\ LET r == sess[s].r
           act == sess[s].act
       IN CASE res[r].st = "Reserved" \/ (Has("SettleNoCas") /\ res[r].st = "Reclaimed") ->
                 /\ res' = [res EXCEPT ![r] = [st |-> "Settled", act |-> act, charged |-> @.charged + act]]
                 /\ Charge(r, act)
            [] res[r].st = "Reclaimed" ->
                 \* A late settle corrects a reclaim at the bound to the true actual.
                 /\ res' = [res EXCEPT ![r] = [st |-> "Settled", act |-> act, charged |-> @.charged + act - Bound]]
                 /\ Charge(r, act - Bound)
            [] OTHER -> UNCHANGED <<res, consumed>>
    /\ Finish(s, [sess[s] EXCEPT !.pc = "outcome"])
    /\ UNCHANGED <<job, badReserve>>

ReleaseCommit(s) ==
    /\ sess[s].pc = "l_commit"
    /\ LET r == sess[s].r IN
         res' = IF res[r].st = "Reserved" THEN [res EXCEPT ![r].st = "Released"] ELSE res
    /\ Finish(s, [sess[s] EXCEPT !.pc = "outcome"])
    /\ UNCHANGED <<job, consumed, badReserve>>

(* The reclaim sweeper: read a Reserved line whose attempt the store sees as
   dead (a plain read), lock the budget rows in sorted order and the
   reservation row, then CAS Reserved to Reclaimed and charge the bound. *)
ReclaimBegin(s, r) ==
    /\ s = Sweeper /\ sess[s].pc = "idle"
    /\ res[r].st = "Reserved" /\ DBDead(r)
    /\ Go(s, [Idle EXCEPT !.pc = "c_lock", !.r = r, !.todo = SortedFor(Slot(r)) \o <<r>>])
    /\ UNCHANGED <<job, res, consumed, badReserve>>

ReclaimLock(s) ==
    /\ sess[s].pc = "c_lock"
    /\ IF sess[s].todo = <<>>
       THEN Go(s, [sess[s] EXCEPT !.pc = "c_commit"])
       ELSE Ask(s, [sess[s] EXCEPT !.todo = Tail(sess[s].todo)], Head(sess[s].todo))
    /\ UNCHANGED <<job, res, consumed, badReserve>>

ReclaimCommit(s) ==
    /\ sess[s].pc = "c_commit"
    /\ LET r == sess[s].r IN
         IF res[r].st = "Reserved"
         THEN /\ res' = [res EXCEPT ![r].st = "Reclaimed", ![r].charged = @ + Bound]
              /\ Charge(r, Bound)
         ELSE UNCHANGED <<res, consumed>>
    /\ Finish(s, Idle)
    /\ UNCHANGED <<job, badReserve>>

-----------------------------------------------------------------------------
InTx(s) == sess[s].pc \in {"acq", "r_lock", "r_check", "s_lock", "l_lock", "s_commit", "l_commit",
                           "c_lock", "c_commit"}

WorkerTxStep(s) == InTx(s) /\ (Acquire(s) \/ ReserveLock(s) \/ ReserveCheck(s) \/ CloseLock(s)
                              \/ SettleCommit(s) \/ ReleaseCommit(s))

SweeperStep == \/ \E r \in ResIds : ReclaimBegin(Sweeper, r)
               \/ Acquire(Sweeper) \/ ReclaimLock(Sweeper) \/ ReclaimCommit(Sweeper)

Next ==
    \/ \E s \in Workers :
         \/ Acquire(s) \/ ReserveBegin(s) \/ ReserveLock(s) \/ ReserveCheck(s) \/ Dispatch(s)
         \/ CloseBegin(s) \/ CloseLock(s) \/ SettleCommit(s) \/ ReleaseCommit(s)
         \/ Outcome(s) \/ Crash(s)
         \/ \E j \in Slots : Claim(s, j)
    \/ SweeperStep
    \/ \E j \in Slots : Lapse(j) \/ Expire(j) \/ Requeue(j)

\* Safety needs no fairness. NoLeak needs a sweeper that keeps running, leases
\* that lapse and expire, and open transactions that finish.
Spec == Init /\ [][Next]_vars

\* The workers start idle and run the same code.
WorkerSymmetry == Permutations(Workers)
FairSpec == /\ Spec
            /\ WF_vars(SweeperStep)
            /\ \A j \in Slots : WF_vars(Lapse(j)) /\ WF_vars(Expire(j))
            /\ \A s \in Workers : WF_vars(WorkerTxStep(s))

-----------------------------------------------------------------------------
(* Properties *)

WaitsFor(s, t) == s # t /\ sess[s].pc = "acq" /\ locks[sess[s].want[1]] = t
RECURSIVE Reach(_, _)
Reach(s, n) == IF n = 0 THEN {}
               ELSE LET nx == {t \in Sessions : WaitsFor(s, t)} IN nx \cup UNION {Reach(t, n - 1) : t \in nx}
NoDeadlock == \A s \in Sessions : s \notin Reach(s, Cardinality(Sessions))

\* Consumed plus the live bounds never pass a Hard limit (every bound holds here).
HardSafety == \A b \in Budgets : consumed[b] + LiveBound(b) <= Limit(b)

\* Each reservation is charged once: its actual when settled (also after a
\* reclaim), its bound when reclaimed, nothing otherwise; consumed is the sum.
RECURSIVE SumOver(_, _)
SumOver(S, f) == IF S = {} THEN 0 ELSE LET x == CHOOSE x \in S : TRUE IN f[x] + SumOver(S \ {x}, f)
Charged == [r \in ResIds |-> res[r].charged]
ChargeOnce ==
    /\ \A r \in ResIds :
         res[r].charged = CASE res[r].st = "Settled" -> res[r].act
                            [] res[r].st = "Reclaimed" -> Bound
                            [] OTHER -> 0
    /\ \A b \in Budgets : consumed[b] = SumOver({r \in ResIds : b \in Matched(Slot(r))}, Charged)

\* A reservation is inserted only by the attempt that holds the live lease.
ReserveOnlyLive == ~badReserve

\* The store sees every truly dead attempt's reservation as dead.
ReclaimSeesDeadAttempt == \A r \in ResIds : (res[r].st = "Reserved" /\ ~TrulyLive(r)) => DBDead(r)

\* Every reservation of a dead attempt is reclaimed (or settled or released by
\* its zombie) in the end.
NoLeak == \A r \in ResIds : [](res[r].st = "Reserved" /\ ~TrulyLive(r) => <>(res[r].st # "Reserved"))

=============================================================================
