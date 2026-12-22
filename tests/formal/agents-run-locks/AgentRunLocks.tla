--------------------------- MODULE AgentRunLocks ---------------------------
(***************************************************************************)
(* The run-row lock orders of BackWave Agents (ADR 0063, issue 0337), at   *)
(* the grain of one row lock or one statement. The model was written       *)
(* before any SQL adapter implemented them.                                *)
(*                                                                         *)
(* The design is in backwave-admin docs: agents-0004 (signal inbox and     *)
(* holds), agents-0006 (dispatch decision transaction), agents-0008        *)
(* (budget anchors), agents-0016 (ContinueRunAsync), issue 0311 (the       *)
(* cancel marker rejects an append), issue 0313 (expiry of a               *)
(* cancel-requested job ends Cancelled), issue 0330 (purge deletes the     *)
(* budget and reservation rows itself), issue 0350 (purge locks, then      *)
(* checks for jobs), and 0340-0342 (the signal insert's foreign-key lock). *)
(* The Core actions cite the Postgres adapter at main 2612754, the 0311    *)
(* marker read and write cite all three adapters there, and expiry cites   *)
(* main 0b3c06d, which has the 0313 fix. The SQL Server branches state the *)
(* locks of SqlServerJobStore at 4cbbec94, and each action's comment cites *)
(* the lines.                                                              *)
(*                                                                         *)
(* The run's rendezvous is its inbox row "I" (ADR 0063 as amended on       *)
(* 2026-12-13): a row of its own, keyed by the run, not a workflows row.   *)
(* PostSignalAsync, DecideAsync, and ContinueRunAsync lock it first. The   *)
(* release of a hold is a Core reschedule of the held successor's job row, *)
(* and takes no inbox row on any adapter. Inside a caller transaction,     *)
(* PostSignalAsync comes before any other write to that run's rows. The    *)
(* earlier design locked the segment's workflows row (mutant               *)
(* RunLockOnWorkflows).                                                    *)
(*                                                                         *)
(* Steps:                                                                  *)
(*  - A session asks for one row lock in one mode ("acq"). It gets the     *)
(*    lock when no other session holds a conflicting mode. On SQL Server   *)
(*    it also waits for every earlier conflicting request in the row's     *)
(*    queue, because the SQL Server lock manager grants in FIFO order. A   *)
(*    conversion, by a session that already holds a lock on the row, is    *)
(*    served before the waiting requests.                                  *)
(*    A foreign-key check on SQL Server and Oracle waits for its lock but  *)
(*    does not keep it.                                                    *)
(*  - Writes are buffered in the session and applied at its commit, so a   *)
(*    plain read by another session sees only committed rows. A locked     *)
(*    row is read on its latest committed version.                         *)
(*  - Locks are kept until the commit.                                     *)
(*                                                                         *)
(* Lock modes per adapter:                                                 *)
(*  - Postgres: KS (FOR KEY SHARE, and every foreign-key check), SH (FOR   *)
(*    SHARE), NKU (FOR NO KEY UPDATE, and an UPDATE of non-key columns),   *)
(*    UPD (FOR UPDATE, DELETE, insert of a key).                           *)
(*  - SQL Server: S (a REPEATABLEREAD read, held to commit), U             *)
(*    (UPDLOCK), X (write), XD (DELETE of a parent row: it also waits for  *)
(*    an uncommitted child row), FKC (an uncommitted child row: it is      *)
(*    taken like S and then blocks only XD). READ_COMMITTED_SNAPSHOT is    *)
(*    on, so a plain read takes no lock.                                   *)
(*  - Oracle: X (FOR UPDATE and every row write), D (DELETE: a child       *)
(*    insert that references the row waits for it), FK (a child insert,    *)
(*    which waits only for D, and an uncommitted child row, which only D   *)
(*    waits for).                                                          *)
(*  - SQLite (BEGIN IMMEDIATE) and In-Memory (_gate) have one writer at a  *)
(*    time, so they cannot deadlock and are not modeled.                   *)
(*                                                                         *)
(* Scenarios:                                                              *)
(*  - "Wait": slot N of segment W1 decides (claims a signal or holds with  *)
(*    successor X = Derive(N, "next")), dispatches, appends, and reports   *)
(*    while two signals are posted, a hold is released, the run is         *)
(*    cancelled, the lease lapses and expires, and a second attempt runs.  *)
(*    The post of g1 runs in a caller transaction that also appends a      *)
(*    member to the run's current segment.                                 *)
(*  - "Drain": the same slot, while one signal is posted (g1, in the same  *)
(*    caller transaction, whose append inserts member C), the run is       *)
(*    cancelled, the reclaim sweeper charges a dead attempt's reservation, *)
(*    and the drained segment is purged.                                   *)
(*  - "Claim": two slots N and P of W1 decide at once while two signals    *)
(*    are posted, so two slots compete for one signal.                     *)
(*  - "RollOver": the roll-over slot X of W1 runs ContinueRunAsync into    *)
(*    W2 with root R, while a signal is posted, W1 is cancelled, a second  *)
(*    attempt of X runs, R decides and dispatches, and W1 is purged. The   *)
(*    cancel of W2 (the sweeper's second pass) has the lock shape of the   *)
(*    cancel of W1 in "Wait", so it is left out to bound the state space.  *)
(*  - "Govern" (SQL Server only): slot N, which claimed g1 before, runs a  *)
(*    T1 that funds a governance decision, appends, and reports, while a   *)
(*    control is lifted, W1 is marked cancelled while the control is       *)
(*    active, a run-scoped budget is set with a job whose parent is N, and *)
(*    W1 is cancelled; the lease lapses and expires, and a second attempt  *)
(*    runs.                                                                *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, Sequences, TLC

CONSTANTS Adapter, Scenario, Mutants, MaxAttempts, Operators

ASSUME Adapter \in {"Postgres", "SqlServer", "Oracle"}
ASSUME Scenario \in {"Wait", "Drain", "RollOver", "Claim", "Govern"}
ASSUME Scenario = "Govern" => Adapter = "SqlServer"
ASSUME Mutants \subseteq {"PostReversed", "DecideNoRunLock", "ContinueNoMarkerCheck",
                          "AppendNoMarkerLock", "AppendKeyShare", "ExpireIgnoresCancel",
                          "CancelInOneTransaction", "PostNoRunLock", "PostNoRecheck",
                          "ContinueFreshId", "ReserveBudgetFirst", "RunLockOnWorkflows",
                          "PostAfterCallerAppend", "PurgeAsIs", "PurgeByCascade",
                          "PostNoSegmentRecheck", "DecideNoClaimCheck", "DecideNoMarkerLock",
                          "PurgeUpdLock", "PurgeNoInboxLock", "ReclaimLocksJob",
                          "ContinueNoMarkerLock", "ContinueNoRunLock",
                          "EpochAfterSegment", "SetParentsAfterBudget"}
ASSUME MaxAttempts \in 1..3
ASSUME Cardinality(Operators) = 2

Has(m) == m \in Mutants
None == "none"

Segs == {"W1", "W2", "W3"}
\* P is a second deciding slot of W1 (scenario Claim). C is the member that the
\* caller transaction of the post of g1 appends (scenario Drain).
Jobs == {"N", "X", "R", "Y", "R3", "P", "C"}
Sigs == {"g1", "g2"}
\* "I" is the run's inbox row. "B" is its run-scoped budget row. "V" is a
\* reservation line (agent_budget_reservations), keyed to its segment. "E" is the
\* agent_control_epoch row and "K" one agent_controls row (scenario Govern).
Rows == Segs \cup Jobs \cup Sigs \cup {"B", "I", "V", "E", "K"}
Workers == {"w1", "w2"}
Sessions == Workers \cup Operators

\* Derive(slot, "next") is the one successor id of a slot: the hold successor
\* and the continue successor are the same row (ADR 0063, agents-0004).
Succ(j) == CASE j = "N" -> "X" [] j = "R" -> "Y" [] OTHER -> None
\* W3 and R3 exist only under the ContinueFreshId mutant.
RootOf(w) == IF w = "W3" THEN "R3" ELSE "R"
\* Job ids are Derive hashes, so their sort order is unrelated to the graph.
IdOrder == <<"X", "C", "N", "Y", "P", "R", "R3">>
SigOrder == <<"g1", "g2">>

\* ----- Lock modes -----
\* The run lock of every inbox, hold, and continue op (0340, 0341, 0342 item 2):
\* the run's inbox row, or the segment's workflows row in the earlier design.
RunRow(w) == IF Has("RunLockOnWorkflows") THEN w ELSE "I"
\* SQL Server takes the inbox row with UPDATE agent_inboxes WITH (ROWLOCK) SET takes =
\* takes + 1, held to commit (TakeInbox, SqlServerJobStore.Agents.cs:156-174 at 4cbbec94),
\* run as the write's lockFirst before its savepoint. The model's inbox row always
\* exists, so the take's first insert and its retry on 2627 or 2601 are not modeled.
RunLock == CASE Adapter = "Postgres" -> "NKU" [] Adapter = "SqlServer" -> "X" [] OTHER -> "X"
\* Purge's lock of the run's inbox row. SQL Server: UPDLOCK, ROWLOCK, READPAST
\* (LockEmptyWorkflowsAsync, SqlServerJobStore.cs:3490). U conflicts with the take's X.
PurgeInboxLock == IF Adapter = "SqlServer" THEN "U" ELSE RunLock
\* The 0311 marker write, MarkWorkflowCancelledAsync in its own transaction: a plain
\* UPDATE ... SET cancelled_at = COALESCE(...) on every adapter (PostgresJobStore.cs:2886,
\* SqlServerJobStore.cs:2974, OracleJobStore.cs:3160; SQL Server :3011 at 4cbbec94). On
\* Postgres it takes NKU.
MarkWrite == IF Adapter = "Postgres" THEN "NKU" ELSE "X"
\* The 0311 marker read of an append, LockAppendTargetAsync, held to commit: Postgres
\* FOR SHARE (PostgresJobStore.cs:2869), SQL Server WITH (REPEATABLEREAD, ROWLOCK)
\* (SqlServerJobStore.cs:2956; :2993 at 4cbbec94), Oracle FOR UPDATE
\* (OracleJobStore.cs:3143; Oracle has no shared row lock). FOR SHARE conflicts with
\* the NKU of the plain UPDATE. FOR KEY SHARE does not (mutant AppendKeyShare).
MarkRead == CASE Adapter = "Postgres" -> (IF Has("AppendKeyShare") THEN "KS" ELSE "SH")
              [] Adapter = "SqlServer" -> "S"
              [] OTHER -> "X"
\* A job row write. On SQL Server every Core write of a job row reads it WITH (UPDLOCK)
\* and then UPDATEs it in the same transaction (claim, outcome, cancel, expiry), or is a
\* plain UPDATE (wake, reschedule). The model asks for X at once: a U request that waits
\* only for X or U holders and then a conversion to X waits for the same sessions, in the
\* same queue order, as one X request.
RowWrite == IF Adapter = "Postgres" THEN "UPD" ELSE "X"
\* The parent row lock of a Core enqueue or append (EnqueueCoreAsync): SQL Server reads
\* each parent WITH (UPDLOCK, ROWLOCK) and never writes it (SqlServerJobStore.cs:332 at
\* 4cbbec94), so it holds U, which T1's shared lock on the job row lets through.
ParentLock == IF Adapter = "SqlServer" THEN "U" ELSE RowWrite
\* SQL Server: UPDLOCK, ROWLOCK, one key per statement in ordinal order (LockBudgetRows,
\* SqlServerJobStore.Budgets.cs:31-42, and LockReserveBudgetsAsync :159 at 4cbbec94).
BudgetLock == CASE Adapter = "Postgres" -> "UPD" [] Adapter = "SqlServer" -> "U" [] OTHER -> "X"
Ins == RowWrite
Del == CASE Adapter = "Postgres" -> "UPD" [] Adapter = "SqlServer" -> "XD" [] OTHER -> "D"
FK == CASE Adapter = "Postgres" -> "KS" [] Adapter = "SqlServer" -> "S" [] OTHER -> "FK"
FKHeld == Adapter = "Postgres"
\* The signal insert's foreign-key lock on the segment row, held to commit
\* (0340-0342): on Postgres the FOR KEY SHARE of the check; on SQL Server and
\* Oracle the uncommitted child row, which a delete of the parent waits for.
PostFK == CASE Adapter = "Postgres" -> "KS" [] Adapter = "SqlServer" -> "FKC" [] OTHER -> "FK"
\* Purge statement 2 with the issue 0350 fix locks the candidate workflows row
\* first: FOR UPDATE on Postgres and Oracle, XLOCK, ROWLOCK, READPAST on SQL Server
\* (SqlServerJobStore.cs:3500 at 4cbbec94).
\* Mutant PurgeUpdLock takes the U lock that the earlier text of 0350 named.
PurgeLockMode == CASE Adapter = "Postgres" -> "UPD"
                   [] Adapter = "SqlServer" -> (IF Has("PurgeUpdLock") THEN "U" ELSE "X")
                   [] OTHER -> "X"

\* FKC is no read lock, so it covers no other mode.
Rank(m) == CASE m = "FKC" -> 0 [] m \in {"KS", "S", "FK"} -> 1 [] m = "SH" -> 2 [] m \in {"NKU", "U"} -> 3
             [] m \in {"UPD", "X"} -> 4 [] OTHER -> 5

\* a is held (or asked for earlier), b is asked for.
Conflict(a, b) ==
    CASE Adapter = "Postgres" ->
            \/ "UPD" \in {a, b}
            \/ a = "NKU" /\ b \in {"SH", "NKU"}
            \/ b = "NKU" /\ a \in {"SH", "NKU"}
      [] Adapter = "SqlServer" ->
            IF a = "FKC" THEN b = "XD"
            ELSE IF b = "FKC" THEN a \in {"X", "XD"}
            ELSE {a, b} \cap {"X", "XD"} # {} \/ (a = "U" /\ b = "U")
      [] OTHER -> "D" \in {a, b} \/ (a = "X" /\ b = "X")

NoWant == [row |-> None, mode |-> None, keep |-> FALSE, next |-> None, tag |-> FALSE]
\* cw: the <<row, mode>> locks that the caller's own append took in a post's transaction.
Idle == [op |-> "idle", pc |-> "idle", j |-> None, a |-> 0, w |-> None, g |-> None, k |-> None,
         todo |-> <<>>, moved |-> {}, want |-> NoWant, dec |-> None, cw |-> {}]

Absent(p) == [ex |-> FALSE, seg |-> "W1", st |-> None, att |-> 0, lapsed |-> FALSE, creq |-> FALSE,
              due |-> None, parent |-> p, kind |-> None]
ParentOf(j) == CASE j = "X" -> "N" [] j = "Y" -> "R" [] OTHER -> None

VARIABLES
    job,         \* jobs rows
    seg,         \* workflows rows (segments): exists, 0311 cancel marker
    sig,         \* agent_signals rows: segment, consumed_by
    hold,        \* agent_holds: slot j decided to hold
    bud,         \* the run-scoped agent_budgets row, keyed to its segment
    resv,        \* the reservation line V: segment, state, slot, attempt
    claims,      \* history: every <<signal, slot>> claim that committed
    flagCancel,  \* history: a commit added live work after a cancel marker
    lifted,      \* the control row K is lifted (scenario Govern)
    locks,       \* row -> set of <<session, mode>>
    queue,       \* row -> waiting sessions in arrival order
    sess,
    opsLeft

dbv == <<job, seg, sig, hold, bud, resv, claims, flagCancel, lifted>>
vars == <<job, seg, sig, hold, bud, resv, claims, flagCancel, lifted, locks, queue, sess, opsLeft>>

NonTerminal(st) == st \in {"Awaiting", "Scheduled", "Leased"}
Live(j, a) == job[j].ex /\ job[j].st = "Leased" /\ job[j].att = a /\ ~job[j].lapsed
OneOf(S) == CHOOSE x \in S : TRUE
Pick(S) == IF "g1" \in S THEN "g1" ELSE "g2"
InOrder(order, S) == SelectSeq(order, LAMBDA x : x \in S)
Pending(w) == {g \in Sigs : sig[g].ex /\ sig[g].seg = w /\ sig[g].by = None}
HoldSucc(w) == {k \in Jobs : job[k].ex /\ job[k].kind = "hold" /\ job[k].seg = w /\ NonTerminal(job[k].st)}
Kids(j) == IF Succ(j) # None /\ job[Succ(j)].ex /\ job[Succ(j)].st = "Awaiting" THEN <<Succ(j)>> ELSE <<>>
ChildState(p) == IF NonTerminal(job[p].st) THEN "Awaiting"
                 ELSE IF job[p].st = "Succeeded" THEN "Scheduled" ELSE "Cancelled"
Members(w) == InOrder(IdOrder, {j \in Jobs : job[j].ex /\ job[j].seg = w /\ NonTerminal(job[j].st)})
CurrentSeg == IF seg["W2"].ex THEN "W2" ELSE "W1"
\* Every job row of the segment is terminal (purge statement 1, and RunEnded of a post).
Drained(w) == seg[w].ex /\ \A j \in Jobs : (job[j].ex /\ job[j].seg = w) => ~NonTerminal(job[j].st)
Claimable == CASE Scenario = "RollOver" -> {"X", "R"} [] Scenario = "Claim" -> {"N", "P"} [] OTHER -> {"N"}
\* In Govern every T1 funds a governance decision, so it takes the control epoch.
Funded == Scenario = "Govern"
\* A funded T1 takes the epoch first (pc "t1e"), unless mutant EpochAfterSegment.
T1Entry == IF Funded /\ ~Has("EpochAfterSegment") THEN "t1e" ELSE "t1"

\* ----- Lock machinery -----
Covered(s, r, m) == \E h \in locks[r] : h[1] = s /\ Rank(h[2]) >= Rank(m)
OthersConflict(s, r, m) == \E h \in locks[r] : h[1] # s /\ Conflict(h[2], m)
Ahead(s, r) == {queue[r][i] : i \in {i \in 1..Len(queue[r]) :
                    \E n \in (i + 1)..Len(queue[r]) : queue[r][n] = s}}
\* On SQL Server a new request waits for every earlier conflicting request in
\* the row's queue. A conversion (the session already holds a lock on the row)
\* is served before the waiting requests. FKC stands for the post's uncommitted
\* child row, not a lock on the segment row, so it makes no conversion.
Queued(s, t, r, m) ==
    /\ Adapter = "SqlServer"
    /\ ~\E h \in locks[r] : h[1] = s /\ h[2] # "FKC"
    /\ t \in Ahead(s, r)
    /\ Conflict(sess[t].want.mode, m)
Grantable(s) ==
    LET w == sess[s].want IN
    /\ ~OthersConflict(s, w.row, w.mode)
    /\ ~\E t \in Sessions : Queued(s, t, w.row, w.mode)
ReleaseAll(s) == [r \in Rows |-> {h \in locks[r] : h[1] # s}]

Go(s, rec) == /\ sess' = [sess EXCEPT ![s] = rec]
              /\ UNCHANGED <<locks, queue>>
\* Ask for row r in mode m, then continue at rec.pc. tag marks a lock of the
\* caller's own append in a post's transaction.
AskT(s, rec, r, m, keep, tag) ==
    IF Covered(s, r, m)
    THEN Go(s, rec)
    ELSE /\ sess' = [sess EXCEPT ![s] = [rec EXCEPT !.pc = "acq",
                        !.want = [row |-> r, mode |-> m, keep |-> keep, next |-> rec.pc, tag |-> tag]]]
         /\ queue' = IF Adapter = "SqlServer" THEN [queue EXCEPT ![r] = Append(@, s)] ELSE queue
         /\ UNCHANGED locks
Ask(s, rec, r, m, keep) == AskT(s, rec, r, m, keep, FALSE)
\* Commit or roll back: release every lock, continue with rec.
Finish(s, rec) == /\ locks' = ReleaseAll(s)
                  /\ sess' = [sess EXCEPT ![s] = rec]
                  /\ UNCHANGED queue

Acquire(s) ==
    /\ sess[s].pc = "acq"
    /\ Grantable(s)
    /\ LET w == sess[s].want IN
         /\ locks' = IF w.keep THEN [locks EXCEPT ![w.row] = @ \cup {<<s, w.mode>>}] ELSE locks
         /\ queue' = [queue EXCEPT ![w.row] = SelectSeq(@, LAMBDA x : x # s)]
         /\ sess' = [sess EXCEPT ![s].pc = w.next, ![s].want = NoWant,
                                  ![s].cw = IF w.tag THEN @ \cup {<<w.row, w.mode>>} ELSE @]
    /\ UNCHANGED <<dbv, opsLeft>>

S(s) == sess[s]
Jb(s) == sess[s].j

\* SQL Server: an UPDLOCK, READPAST read (the claim, SqlServerJobStore.cs:597, and
\* expiry, :1396 at 4cbbec94) can lock row r now. It skips a row whose granted lock
\* or earlier request conflicts with U, so it does not skip a job row that T1 holds
\* in S. SKIP LOCKED on Postgres and Oracle skips a row that any lock conflicts
\* with the FOR UPDATE.
SkipGrantable(s, r) ==
    /\ ~\E h \in locks[r] : h[1] # s /\ Conflict(h[2], "U")
    /\ ~\E i \in 1..Len(queue[r]) : queue[r][i] # s /\ Conflict(sess[queue[r][i]].want.mode, "U")
\* SQL Server only, reached when another session holds row r in S: the read takes
\* U, and the UPDATE of the same statement asks for X as a conversion, which waits
\* for the S holders and goes before any request queued after it. With no other
\* holder the model takes the row at once, which leaves out an S request granted
\* between the read and the UPDATE.
SkipThenWrite(s, rec, r, next) ==
    /\ locks' = [locks EXCEPT ![r] = @ \cup {<<s, "U">>}]
    /\ sess' = [sess EXCEPT ![s] = [rec EXCEPT !.pc = "acq",
                    !.want = [row |-> r, mode |-> "X", keep |-> TRUE, next |-> next, tag |-> FALSE]]]
    /\ queue' = [queue EXCEPT ![r] = Append(@, s)]

-----------------------------------------------------------------------------
Init ==
    /\ job = [j \in Jobs |->
                CASE Scenario # "RollOver" /\ j = "N" ->
                        [ex |-> TRUE, seg |-> "W1", st |-> "Leased", att |-> 1, lapsed |-> FALSE,
                         creq |-> FALSE, due |-> "now", parent |-> None, kind |-> "node"]
                  [] Scenario = "RollOver" /\ j = "N" ->
                        [ex |-> TRUE, seg |-> "W1", st |-> "Succeeded", att |-> 1, lapsed |-> FALSE,
                         creq |-> FALSE, due |-> "now", parent |-> None, kind |-> "node"]
                  [] Scenario = "Claim" /\ j = "P" ->
                        [ex |-> TRUE, seg |-> "W1", st |-> "Leased", att |-> 1, lapsed |-> FALSE,
                         creq |-> FALSE, due |-> "now", parent |-> None, kind |-> "node"]
                  [] Scenario = "RollOver" /\ j = "X" ->
                        [ex |-> TRUE, seg |-> "W1", st |-> "Leased", att |-> 1, lapsed |-> FALSE,
                         creq |-> FALSE, due |-> "now", parent |-> "N", kind |-> "rollover"]
                  [] OTHER -> Absent(ParentOf(j))]
    /\ seg = [w \in Segs |-> [ex |-> w = "W1", marker |-> FALSE]]
    /\ sig = [g \in Sigs |-> IF Scenario \in {"RollOver", "Govern"} /\ g = "g1"
                             THEN [ex |-> TRUE, seg |-> "W1", by |-> "N"]
                             ELSE [ex |-> FALSE, seg |-> "W1", by |-> None]]
    /\ hold = [j \in Jobs |-> FALSE]
    /\ bud = [ex |-> TRUE, seg |-> "W1"]
    /\ resv = [ex |-> FALSE, seg |-> "W1", st |-> None, j |-> None, a |-> 0]
    /\ claims = IF Scenario \in {"RollOver", "Govern"} THEN {<<"g1", "N">>} ELSE {}
    /\ flagCancel = FALSE
    /\ lifted = FALSE
    /\ locks = [r \in Rows |-> {}]
    /\ queue = [r \in Rows |-> <<>>]
    /\ sess = [s \in Sessions |->
                 CASE s = "w1"
                      -> [Idle EXCEPT !.op = "attempt", !.a = 1,
                            !.j = IF Scenario = "RollOver" THEN "X" ELSE "N",
                            !.pc = IF Scenario = "RollOver" THEN "continue" ELSE "decide"]
                   [] s = "w2" /\ Scenario = "Claim"
                      -> [Idle EXCEPT !.op = "attempt", !.a = 1, !.j = "P", !.pc = "decide"]
                   [] OTHER -> Idle]
    /\ opsLeft = CASE Scenario = "Wait" -> {"post_g1", "post_g2", "release", "cancel_W1"}
                   [] Scenario = "Drain" -> {"post_g1", "cancel_W1", "purge", "reclaim"}
                   [] Scenario = "Claim" -> {"post_g1", "post_g2"}
                   [] Scenario = "Govern" -> {"lift", "mark_active", "set", "cancel_W1"}
                   [] OTHER -> {"post_g2", "cancel_W1", "purge"}

-----------------------------------------------------------------------------
(* Environment and workers *)

\* A lease lapses at any time. A lapsed lease never renews.
Lapse(j) ==
    /\ job[j].ex /\ job[j].st = "Leased" /\ ~job[j].lapsed
    /\ job' = [job EXCEPT ![j].lapsed = TRUE]
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, locks, queue, sess, lifted, opsLeft>>

\* Core claim: one statement, FOR UPDATE SKIP LOCKED (PostgresJobStore.cs:633-661).
\* On SQL Server (SqlServerJobStore.cs:596-613 at 4cbbec94) UPDLOCK, READPAST passes a
\* row that another session holds only in S (T1 of a zombie attempt), and the claim's
\* UPDATE then waits for that session's commit (ClaimWait).
ClaimAttempt(j) == [Idle EXCEPT !.op = "attempt", !.j = j, !.a = job[j].att + 1,
                                !.pc = IF job[j].kind = "rollover" THEN "continue" ELSE "decide"]
Claimed(j) == [job EXCEPT ![j].st = "Leased", ![j].att = @ + 1, ![j].lapsed = FALSE]

Claim(s, j) ==
    /\ s \in Workers /\ S(s).op = "idle"
    /\ j \in Claimable
    /\ job[j].ex /\ job[j].st = "Scheduled" /\ job[j].due = "now"
    \* R gets one attempt: a second attempt of a deciding slot is checked on N in "Wait".
    /\ job[j].att < (IF j = "R" THEN 1 ELSE MaxAttempts)
    /\ IF Adapter = "SqlServer" THEN SkipGrantable(s, j) ELSE ~\E h \in locks[j] : h[1] # s
    /\ IF ~\E h \in locks[j] : h[1] # s
       THEN /\ job' = Claimed(j)
            /\ sess' = [sess EXCEPT ![s] = ClaimAttempt(j)]
            /\ UNCHANGED <<locks, queue>>
       ELSE /\ SkipThenWrite(s, [Idle EXCEPT !.op = "claim", !.j = j], j, "cl_apply")
            /\ UNCHANGED job
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

\* The claim's UPDATE after the wait. Its U lock kept every other job row write
\* out, so the job is still Scheduled.
ClaimWait(s) ==
    /\ S(s).pc = "cl_apply"
    /\ job' = Claimed(Jb(s))
    /\ Finish(s, ClaimAttempt(Jb(s)))
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

\* A worker dies between transactions. Its lease lapses later.
Crash(s) ==
    /\ s \in Workers /\ S(s).op = "attempt"
    /\ S(s).pc \in {"decide", "t1e", "t1", "append", "outcome", "continue"}
    /\ sess' = [sess EXCEPT ![s] = Idle]
    /\ UNCHANGED <<dbv, locks, queue, opsLeft>>

(* DecideAsync (agents-0004): lock the run's inbox row; read back the slot's
   claim, then whether the segment exists, then the slot's hold; else, if the
   slot's job row is Leased and not cancel-requested, claim the lowest pending
   signal; else append the hold successor through the Core append (the 0311
   marker read of LockAppendTargetAsync, the existence read, then the parent
   row lock of the Core enqueue, PostgresJobStore.cs:334-337) and insert the
   hold row. The adapters read the slot with plain reads in one statement
   (ReadSlotAsync and EarlierOrEnded in each *JobStore.SignalInbox.cs). The
   lease check reads only the state, not the attempt or the lease expiry, so
   a lapsed or earlier attempt still decides for its slot, and no adapter
   reads the cancel marker before a claim: only the hold path's append reads
   it. *)
DecideBegin(s) ==
    /\ S(s).pc = "decide"
    /\ LET rec == [S(s) EXCEPT !.pc = "d_check", !.w = job[Jb(s)].seg] IN
         IF Has("DecideNoRunLock") THEN Go(s, rec) ELSE Ask(s, rec, RunRow(rec.w), RunLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

DecideCheck(s) ==
    /\ S(s).pc = "d_check"
    /\ LET j == Jb(s)
           w == S(s).w
           claimed == {g \in Sigs : sig[g].ex /\ sig[g].by = j}
       IN CASE claimed # {} ->
                 Finish(s, [S(s) EXCEPT !.pc = T1Entry])
            [] ~seg[w].ex ->
                 Finish(s, Idle)  \* RunEnded
            [] hold[j] ->
                 Finish(s, [S(s) EXCEPT !.pc = "outcome"])
            [] ~(job[j].ex /\ job[j].st = "Leased") \/ job[j].creq ->
                 Finish(s, Idle)  \* NotLive, or RunEnded for a pending cancel
            [] Pending(w) # {} ->
                 Ask(s, [S(s) EXCEPT !.pc = "d_claim", !.g = Pick(Pending(w))], Pick(Pending(w)), RowWrite, TRUE)
            [] Succ(j) = None ->
                 Finish(s, Idle)  \* P's hold path has N's shape and is not modeled
            [] Has("DecideNoMarkerLock") ->
                 Go(s, [S(s) EXCEPT !.pc = "d_mark"])
            [] OTHER ->
                 Ask(s, [S(s) EXCEPT !.pc = "d_mark"], w, MarkRead, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

\* The marker read of the hold successor's append, then its existence read
\* (JobExistsAsync, a plain read: an existing member returns DuplicateMember).
DecideMark(s) ==
    /\ S(s).pc = "d_mark"
    /\ IF ~seg[S(s).w].ex \/ seg[S(s).w].marker \/ job[Succ(Jb(s))].ex
       THEN Finish(s, Idle)
       ELSE Ask(s, [S(s) EXCEPT !.pc = "d_hold1"], Jb(s), ParentLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

\* UPDATE agent_signals SET consumed_by = @slot WHERE ... AND consumed_by IS NULL,
\* checked again on the locked row. Mutant DecideNoClaimCheck drops the
\* consumed_by IS NULL clause.
DecideClaim(s) ==
    /\ S(s).pc = "d_claim"
    /\ LET g == S(s).g IN
         IF sig[g].ex /\ (sig[g].by = None \/ Has("DecideNoClaimCheck")) /\ sig[g].seg = S(s).w
         THEN /\ sig' = [sig EXCEPT ![g].by = Jb(s)]
              /\ claims' = claims \cup {<<g, Jb(s)>>}
              /\ Finish(s, [S(s) EXCEPT !.pc = T1Entry])
         ELSE /\ Go(s, [S(s) EXCEPT !.pc = "d_check"])
              /\ UNCHANGED <<sig, claims>>
    /\ UNCHANGED <<job, seg, hold, bud, resv, flagCancel, lifted, opsLeft>>

DecideHold1(s) ==
    /\ S(s).pc = "d_hold1"
    /\ Ask(s, [S(s) EXCEPT !.pc = "d_hold2"], Succ(Jb(s)), Ins, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

DecideHold2(s) ==
    /\ S(s).pc = "d_hold2"
    /\ LET j == Jb(s)
           k == Succ(j)
           w == S(s).w
       IN IF job[k].ex
          THEN /\ Finish(s, Idle)  \* DuplicateMember: another attempt decided first
               /\ UNCHANGED <<job, hold, flagCancel>>
          ELSE /\ job' = [job EXCEPT ![k] = [ex |-> TRUE, seg |-> w, st |-> ChildState(j), att |-> 0,
                             lapsed |-> FALSE, creq |-> FALSE, due |-> "far", parent |-> j, kind |-> "hold"]]
               /\ hold' = [hold EXCEPT ![j] = TRUE]
               /\ flagCancel' = (flagCancel \/ seg[w].marker)
               /\ Finish(s, [S(s) EXCEPT !.pc = "outcome"])
    /\ UNCHANGED <<seg, sig, bud, resv, claims, lifted, opsLeft>>

(* Dispatch decision transaction T1 (agents-0006 step 3, agents-0008 Reserve):
   lock the segment's workflows row in the mode that a foreign-key check
   needs, held to commit, then lock the budget anchor rows, check the attempt
   is live (a plain read in the conditional insert), insert the reservation
   line V (foreign key to the segment's workflows row) and the decision row (no
   foreign key). Only the first T1 of a scenario inserts V: a later line has
   the same lock shape. The design as written (mutant ReserveBudgetFirst) locks the
   budget rows first, and only the foreign key of the reservation insert
   reaches the segment row. That order deadlocks with purge, whose delete of
   the segment row cascades into the run-scoped budget row. *)
\* SQL Server: WITH (REPEATABLEREAD, ROWLOCK), a shared lock held to commit (LockSegment,
\* SqlServerJobStore.Budgets.cs:23-27 at 4cbbec94), not HOLDLOCK: HOLDLOCK would also
\* lock the key range when the row is absent, which the model has no rows for.
T1SegLock == CASE Adapter = "Postgres" -> "KS" [] Adapter = "SqlServer" -> "S" [] OTHER -> "X"
\* On Oracle, T1 then locks the slot's job row FOR UPDATE and reads the attempt
\* under that lock, held to commit (OracleJobStore.Budgets.cs): Oracle has no
\* shared row lock to hold the attempt-live read. On SQL Server T1 reads the job
\* row WITH (REPEATABLEREAD, ROWLOCK) with the live predicates, a shared lock held
\* to commit (LockLiveAttemptAsync, SqlServerJobStore.GovernanceAudit.cs:121-138,
\* in the same batch as LockSegment, from ReserveCoreAsync, Budgets.cs:105-130).
\* The job row comes before the budget rows, as the lock order ranks them. The
\* model reads the attempt after the budget rows (T1Live): the job row's lock
\* keeps every write of it out until the commit, so only the lapse of the lease
\* can come between, and that only adds AttemptNotLive outcomes.
T1JobLocked == Adapter \in {"Oracle", "SqlServer"} /\ ~Has("ReserveBudgetFirst")
T1JobLock == IF Adapter = "SqlServer" THEN "S" ELSE RowWrite

(* A T1 that funds a governance decision reads the control epoch row
   WITH (REPEATABLEREAD, ROWLOCK), a shared lock held to commit, as the first
   statement of the batch that then locks the segment row and the job row
   (EpochShareLock, SqlServerJobStore.GovernanceAudit.cs:24-25, put before
   LockSegment by ReserveCoreAsync, Budgets.cs:109-112 at 4cbbec94). Mutant
   EpochAfterSegment puts it after the segment row. The decision's approval
   row and its audit record are new keys under these locks, so the model
   leaves them out. *)
EpochShare == "S"

T1Epoch(s) ==
    /\ S(s).pc = "t1e"
    /\ Ask(s, [S(s) EXCEPT !.pc = "t1"], "E", EpochShare, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

T1EpochLate(s) ==
    /\ S(s).pc = "t1_ep"
    /\ Ask(s, [S(s) EXCEPT !.pc = IF T1JobLocked THEN "t1_job" ELSE "t1_budget"], "E", EpochShare, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

T1Begin(s) ==
    /\ S(s).pc = "t1"
    /\ LET next == CASE Funded /\ Has("EpochAfterSegment") -> "t1_ep"
                      [] T1JobLocked -> "t1_job"
                      [] OTHER -> "t1_budget" IN
         IF Has("ReserveBudgetFirst")
         THEN Go(s, [S(s) EXCEPT !.pc = next])
         ELSE Ask(s, [S(s) EXCEPT !.pc = next], job[Jb(s)].seg, T1SegLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

T1Job(s) ==
    /\ S(s).pc = "t1_job"
    /\ Ask(s, [S(s) EXCEPT !.pc = "t1_budget"], Jb(s), T1JobLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

T1Budget(s) ==
    /\ S(s).pc = "t1_budget"
    /\ IF bud.ex THEN Ask(s, [S(s) EXCEPT !.pc = "t1_live"], "B", BudgetLock, TRUE)
                 ELSE Go(s, [S(s) EXCEPT !.pc = "t1_live"])
    /\ UNCHANGED <<dbv, opsLeft>>

\* The live read and the reservation insert can be separate statements, so the
\* foreign-key request is its own step.
T1Live(s) ==
    /\ S(s).pc = "t1_live"
    /\ IF ~Live(Jb(s), S(s).a)
       THEN Finish(s, Idle)  \* AttemptNotLive
       ELSE Go(s, [S(s) EXCEPT !.pc = "t1_fk"])
    /\ UNCHANGED <<dbv, opsLeft>>

T1Fk(s) ==
    /\ S(s).pc = "t1_fk"
    /\ IF resv.ex
       THEN Ask(s, [S(s) EXCEPT !.pc = "t1_commit"], job[Jb(s)].seg, FK, FKHeld)
       ELSE Ask(s, [S(s) EXCEPT !.pc = "t1_fk2"], "V", Ins, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

T1Fk2(s) ==
    /\ S(s).pc = "t1_fk2"
    /\ Ask(s, [S(s) EXCEPT !.pc = "t1_commit", !.dec = "V"], job[Jb(s)].seg, FK, FKHeld)
    /\ UNCHANGED <<dbv, opsLeft>>

T1Commit(s) ==
    /\ S(s).pc = "t1_commit"
    /\ resv' = IF S(s).dec = "V" /\ ~resv.ex
                THEN [ex |-> TRUE, seg |-> job[Jb(s)].seg, st |-> "Reserved", j |-> Jb(s), a |-> S(s).a]
                ELSE resv
    /\ Finish(s, [S(s) EXCEPT !.pc = IF Jb(s) = "N" THEN "append" ELSE "outcome", !.dec = None])
    /\ UNCHANGED <<job, seg, sig, hold, bud, claims, flagCancel, lifted, opsLeft>>

(* The slot's Core append of its continue successor at the end of the handler
   (EnqueueWorkflowCoreAsync, PostgresJobStore.cs:2711-2862), with the 0311
   fix: read the marker under a lock held to commit (LockAppendTargetAsync,
   2726 and 2865-2876), read whether the member exists (JobExistsAsync, a
   plain read), then lock the parent row (EnqueueCoreAsync 334-337), insert
   the member (foreign key to the segment). *)
AppendBegin(s) ==
    /\ S(s).pc = "append"
    /\ LET rec == [S(s) EXCEPT !.pc = "a_check", !.w = job[Jb(s)].seg] IN
         IF Has("AppendNoMarkerLock") THEN Go(s, rec) ELSE Ask(s, rec, rec.w, MarkRead, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

AppendCheck(s) ==
    /\ S(s).pc = "a_check"
    /\ IF ~seg[S(s).w].ex \/ seg[S(s).w].marker \/ job[Succ(Jb(s))].ex
       THEN Finish(s, [S(s) EXCEPT !.pc = "outcome"])  \* WorkflowNotFound, WorkflowCancelled, DuplicateMember
       ELSE Ask(s, [S(s) EXCEPT !.pc = "a_ins"], Jb(s), ParentLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

AppendIns(s) ==
    /\ S(s).pc = "a_ins"
    /\ Ask(s, [S(s) EXCEPT !.pc = "a_fk"], Succ(Jb(s)), Ins, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

AppendFk(s) ==
    /\ S(s).pc = "a_fk"
    /\ IF job[Succ(Jb(s))].ex
       THEN Finish(s, [S(s) EXCEPT !.pc = "outcome"])  \* DuplicateMember
       ELSE Ask(s, [S(s) EXCEPT !.pc = "a_commit"], S(s).w, FK, FKHeld)
    /\ UNCHANGED <<dbv, opsLeft>>

AppendCommit(s) ==
    /\ S(s).pc = "a_commit"
    /\ LET j == Jb(s) IN
         /\ job' = [job EXCEPT ![Succ(j)] = [ex |-> TRUE, seg |-> S(s).w, st |-> ChildState(j), att |-> 0,
                       lapsed |-> FALSE, creq |-> FALSE, due |-> "now", parent |-> j, kind |-> "next"]]
         /\ flagCancel' = (flagCancel \/ seg[S(s).w].marker)
    /\ Finish(s, [S(s) EXCEPT !.pc = "outcome"])
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, lifted, opsLeft>>

(* ReportOutcome success: the fenced UPDATE of the job row, then the child
   latches, children locked in sorted id order (PostgresJobStore.cs:1195-1340). *)
OutBegin(s) ==
    /\ S(s).pc = "outcome"
    /\ Ask(s, [S(s) EXCEPT !.pc = "o_fence"], Jb(s), RowWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

OutFence(s) ==
    /\ S(s).pc = "o_fence"
    /\ IF ~Live(Jb(s), S(s).a)
       THEN Finish(s, Idle)
       ELSE Go(s, [S(s) EXCEPT !.pc = "o_kids", !.todo = Kids(Jb(s))])
    /\ UNCHANGED <<dbv, opsLeft>>

OutKids(s) ==
    /\ S(s).pc = "o_kids"
    /\ IF S(s).todo = <<>>
       THEN LET j == Jb(s) IN
            /\ job' = [i \in Jobs |->
                         IF i = j THEN [job[i] EXCEPT !.st = "Succeeded"]
                         ELSE IF job[i].ex /\ job[i].parent = j /\ job[i].st = "Awaiting"
                              THEN [job[i] EXCEPT !.st = "Scheduled"]
                              ELSE job[i]]
            /\ Finish(s, Idle)
       ELSE /\ Ask(s, [S(s) EXCEPT !.todo = Tail(S(s).todo)], Head(S(s).todo), RowWrite, TRUE)
            /\ UNCHANGED job
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

(* ContinueRunAsync (agents-0016, issue 0333 item 3): lock the run's inbox
   row, read the old segment's marker under the 0311 marker-read lock and
   refuse on it, create the next segment and its root (a repeat gets
   DuplicateWorkflow), move unconsumed signals in order, repoint the
   run-scoped budget row. SQL Server (SqlServerJobStore.RunContinuation.cs at
   4cbbec94): the inbox take as lockFirst (:41-48), LockAppendTargetAsync
   (:58), the Core create of the new segment (:79), and one batch that moves
   the signals in one UPDATE, locks the budget rows with LockBudgetRows and
   repoints them, and inserts the continuation row (:123-129). *)
\* Mutant ContinueNoRunLock leaves out the inbox take.
ContBegin(s) ==
    /\ S(s).pc = "continue"
    /\ IF Has("ContinueNoRunLock") THEN Go(s, [S(s) EXCEPT !.pc = "k_mark"])
       ELSE Ask(s, [S(s) EXCEPT !.pc = "k_mark"], RunRow("W1"), RunLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

\* Mutant ContinueNoMarkerLock reads the marker without a lock: ContCheck still
\* refuses on it, with a plain read.
ContMark(s) ==
    /\ S(s).pc = "k_mark"
    /\ IF Has("ContinueNoMarkerCheck") \/ Has("ContinueNoMarkerLock") THEN Go(s, [S(s) EXCEPT !.pc = "k_check"])
                                       ELSE Ask(s, [S(s) EXCEPT !.pc = "k_check"], "W1", MarkRead, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

ContCheck(s) ==
    /\ S(s).pc = "k_check"
    /\ LET nw == IF Has("ContinueFreshId") /\ S(s).a > 1 THEN "W3" ELSE "W2" IN
         CASE ~seg["W1"].ex \/ (seg["W1"].marker /\ ~Has("ContinueNoMarkerCheck")) ->
                Finish(s, [S(s) EXCEPT !.pc = "outcome"])
           [] seg[nw].ex ->
                Finish(s, [S(s) EXCEPT !.pc = "outcome"])  \* DuplicateWorkflow
           [] OTHER ->
                Ask(s, [S(s) EXCEPT !.pc = "k_root", !.w = nw], nw, Ins, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

ContRoot(s) ==
    /\ S(s).pc = "k_root"
    /\ Ask(s, [S(s) EXCEPT !.pc = "k_move", !.todo = InOrder(SigOrder, Pending("W1")),
                           !.moved = Pending("W1")], RootOf(S(s).w), Ins, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

ContMove(s) ==
    /\ S(s).pc = "k_move"
    /\ IF S(s).todo = <<>>
       THEN IF bud.ex /\ bud.seg = "W1"
            THEN Ask(s, [S(s) EXCEPT !.pc = "k_commit"], "B", BudgetLock, TRUE)
            ELSE Go(s, [S(s) EXCEPT !.pc = "k_commit"])
       ELSE Ask(s, [S(s) EXCEPT !.todo = Tail(S(s).todo)], Head(S(s).todo), RowWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

ContCommit(s) ==
    /\ S(s).pc = "k_commit"
    /\ LET w == S(s).w IN
         /\ seg' = [seg EXCEPT ![w] = [ex |-> TRUE, marker |-> FALSE]]
         /\ job' = [job EXCEPT ![RootOf(w)] = [ex |-> TRUE, seg |-> w, st |-> "Scheduled", att |-> 0,
                       lapsed |-> FALSE, creq |-> FALSE, due |-> "now", parent |-> None, kind |-> "node"]]
         /\ sig' = [g \in Sigs |-> IF g \in S(s).moved /\ sig[g].ex /\ sig[g].by = None /\ sig[g].seg = "W1"
                                   THEN [sig[g] EXCEPT !.seg = w] ELSE sig[g]]
         /\ bud' = IF bud.ex /\ bud.seg = "W1" THEN [bud EXCEPT !.seg = w] ELSE bud
         /\ flagCancel' = (flagCancel \/ seg["W1"].marker)
    /\ Finish(s, [S(s) EXCEPT !.pc = "outcome"])
    /\ UNCHANGED <<hold, resv, claims, lifted, opsLeft>>

-----------------------------------------------------------------------------
(* Operators and sweepers *)

\* The reclaim sweeper's plain read: a Reserved line whose attempt the store sees as dead.
Reclaimable == resv.ex /\ resv.st = "Reserved" /\ ~Live(resv.j, resv.a)

StartOp(s, o) ==
    /\ s \in Operators /\ S(s).op = "idle"
    /\ o \in opsLeft
    /\ o = "cancel_W2" => seg["W2"].ex
    /\ o = "reclaim" => Reclaimable
    /\ opsLeft' = opsLeft \ {o}
    /\ sess' = [sess EXCEPT ![s] =
                 CASE o = "post_g1" -> [Idle EXCEPT !.op = o, !.pc = "p_read", !.g = "g1"]
                   [] o = "post_g2" -> [Idle EXCEPT !.op = o, !.pc = "p_read", !.g = "g2"]
                   [] o = "release" -> [Idle EXCEPT !.op = o, !.pc = "r_read"]
                   [] o = "cancel_W1" -> [Idle EXCEPT !.op = o, !.pc = "c_lock", !.w = "W1"]
                   [] o = "cancel_W2" -> [Idle EXCEPT !.op = o, !.pc = "c_lock", !.w = "W2"]
                   [] o = "reclaim" -> [Idle EXCEPT !.op = o, !.pc = "v_budget"]
                   [] o = "lift" -> [Idle EXCEPT !.op = o, !.pc = "l_epoch"]
                   [] o = "mark_active" -> [Idle EXCEPT !.op = o, !.pc = "m_ctrl", !.w = "W1"]
                   [] o = "set" -> [Idle EXCEPT !.op = o, !.pc = "b_inbox"]
                   [] OTHER -> [Idle EXCEPT !.op = o, !.pc = "u_jobs"]]
    /\ UNCHANGED <<dbv, locks, queue>>

(* PostSignalAsync (agents-0004, 0340-0342): find the current segment
   (agents-0016: the one with no continue successor, lock the run, check
   again), lock the run's inbox row, reject RunEnded (the segment is gone,
   cancelled, or drained), reschedule every Wait hold's successor to now,
   then insert the signal, whose foreign-key check locks the segment row
   until commit. Every adapter wakes before it stores the signal
   (PostSignalCoreAsync in each *JobStore.SignalInbox.cs). At commit, a
   segment that purge deleted meanwhile makes the post return RunEnded, not
   a foreign-key error (mutant PostNoSegmentRecheck).
   The post of g1 in Wait and Drain runs in a caller transaction that also
   appends member C with no parents to the current segment: the 0311 marker
   read, then the member insert, whose foreign-key check the marker-read
   lock covers. A rejected caller append rolls the transaction back. The
   rule puts the post before that write; mutant PostAfterCallerAppend puts
   it after. *)
CallerTx(s) == S(s).op = "post_g1" /\ Scenario \in {"Wait", "Drain"}
\* C is a job row only in Drain, where purge runs. In Wait the caller append keeps its lock only.
CallerMember == Scenario = "Drain"

PostRead(s) ==
    /\ S(s).pc = "p_read"
    /\ LET cur == CurrentSeg
           hs == HoldSucc(cur)
           rec == [S(s) EXCEPT !.pc = IF CallerTx(s) /\ Has("PostAfterCallerAppend") THEN "p_cw" ELSE "p_run",
                               !.w = cur, !.k = None, !.dec = None, !.cw = {}]
       IN IF Has("PostReversed") /\ hs # {}
          THEN Ask(s, [rec EXCEPT !.k = OneOf(hs)], OneOf(hs), RowWrite, TRUE)
          ELSE Go(s, rec)
    /\ UNCHANGED <<dbv, opsLeft>>

\* The caller's append: the marker read of LockAppendTargetAsync, held to commit.
PostCallerAppend(s) ==
    /\ S(s).pc = "p_cw"
    /\ AskT(s, [S(s) EXCEPT !.pc = "p_cm"], S(s).w, MarkRead, TRUE, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

PostCallerMember(s) ==
    /\ S(s).pc = "p_cm"
    /\ LET w == S(s).w
           nx == IF Has("PostAfterCallerAppend") THEN "p_run" ELSE "p_commit"
       IN CASE ~seg[w].ex \/ seg[w].marker ->
                 Finish(s, Idle)  \* WorkflowNotFound or WorkflowCancelled: the caller rolls back
            [] CallerMember ->
                 AskT(s, [S(s) EXCEPT !.pc = nx, !.dec = "C"], "C", Ins, TRUE, TRUE)
            [] OTHER ->
                 Go(s, [S(s) EXCEPT !.pc = nx])
    /\ UNCHANGED <<dbv, opsLeft>>

PostRun(s) ==
    /\ S(s).pc = "p_run"
    /\ IF Has("PostNoRunLock") THEN Go(s, [S(s) EXCEPT !.pc = "p_check"])
                               ELSE Ask(s, [S(s) EXCEPT !.pc = "p_check"], RunRow(S(s).w), RunLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

PostCheck(s) ==
    /\ S(s).pc = "p_check"
    /\ LET w == S(s).w IN
         CASE w = "W1" /\ seg["W2"].ex /\ ~Has("PostNoRecheck") ->
                Finish(s, [S(s) EXCEPT !.pc = "p_read"])  \* continued meanwhile: retry on the new segment
           [] ~seg[w].ex \/ seg[w].marker \/ Drained(w) ->
                Finish(s, Idle)  \* RunEnded
           [] OTHER ->
                Go(s, [S(s) EXCEPT !.pc = "p_wake"])
    /\ UNCHANGED <<dbv, opsLeft>>

\* The wake: a plain read of the Wait holds' successors, then each job row.
PostWake(s) ==
    /\ S(s).pc = "p_wake"
    /\ LET hs == {k \in HoldSucc(S(s).w) : job[k].due = "far"} IN
         IF hs = {} THEN Go(s, [S(s) EXCEPT !.pc = "p_ins", !.k = None])
                    ELSE Ask(s, [S(s) EXCEPT !.pc = "p_ins", !.k = OneOf(hs)], OneOf(hs), RowWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

PostIns(s) ==
    /\ S(s).pc = "p_ins"
    /\ Ask(s, [S(s) EXCEPT !.pc = "p_fk"], S(s).g, Ins, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

\* The foreign-key check of the signal insert, held to commit.
PostFk(s) ==
    /\ S(s).pc = "p_fk"
    /\ LET nx == IF CallerTx(s) /\ ~Has("PostAfterCallerAppend") THEN "p_cw" ELSE "p_commit" IN
         Ask(s, [S(s) EXCEPT !.pc = nx], S(s).w, PostFK, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

PostCommit(s) ==
    /\ S(s).pc = "p_commit"
    /\ LET w == S(s).w
           k == S(s).k
           c == S(s).dec = "C"
       IN IF ~seg[w].ex /\ ~Has("PostNoSegmentRecheck")
          THEN /\ Finish(s, Idle)  \* purge won: RunEnded, the caller rolls back
               /\ UNCHANGED <<job, sig, flagCancel>>
          ELSE /\ sig' = [sig EXCEPT ![S(s).g] = [ex |-> TRUE, seg |-> w, by |-> None]]
               /\ job' = [i \in Jobs |->
                           CASE i = k /\ k # None /\ job[i].ex /\ NonTerminal(job[i].st) ->
                                  [job[i] EXCEPT !.due = "now"]
                             [] i = "C" /\ c ->
                                  [ex |-> TRUE, seg |-> w, st |-> "Scheduled", att |-> 0, lapsed |-> FALSE,
                                   creq |-> FALSE, due |-> "now", parent |-> None, kind |-> "caller"]
                             [] OTHER -> job[i]]
               /\ flagCancel' = (flagCancel \/ (c /\ seg[w].marker))
               /\ Finish(s, Idle)
    /\ UNCHANGED <<seg, hold, bud, resv, claims, lifted, opsLeft>>

(* The release of a hold: the slot runner after a control lifted
   (AgentSlotRunner.cs:382) and the control sweep (AgentControlSweep.cs:246)
   call the Core RescheduleAsync on the held successor. It takes no inbox row
   and reads no cancel marker: a plain read finds the hold, and one UPDATE of
   the successor's job row WHERE state IN (0, 1) moves it to now
   (RescheduleCoreAsync in each store). *)
RelRead(s) ==
    /\ S(s).pc = "r_read"
    /\ LET hs == HoldSucc(CurrentSeg) IN
         IF hs = {} THEN Go(s, Idle)
         ELSE Ask(s, [S(s) EXCEPT !.pc = "r_commit", !.k = OneOf(hs)], OneOf(hs), RowWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

RelCommit(s) ==
    /\ S(s).pc = "r_commit"
    /\ job' = IF job[S(s).k].st \in {"Scheduled", "Awaiting"} THEN [job EXCEPT ![S(s).k].due = "now"] ELSE job
    /\ Finish(s, Idle)
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

(* Cancel of one segment, the 0311 fix (CancelWorkflowAsync,
   WorkflowOperatorExtensions.cs:51-80): commit the marker first, a plain
   UPDATE of the segment's workflows row in its own transaction
   (MarkWorkflowCancelledAsync), then read the members and cancel each in its
   own CancelJobAsync transaction (PostgresJobStore.cs:1718-1776), which
   locks the job row and then its children. The agent-control-sweep cancels
   every segment of the run, W2 included (agents-0016). *)
CancelLock(s) ==
    /\ S(s).pc = "c_lock"
    /\ IF ~seg[S(s).w].ex THEN Go(s, Idle)
                          ELSE Ask(s, [S(s) EXCEPT !.pc = "c_mark"], S(s).w, MarkWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

CancelMark(s) ==
    /\ S(s).pc = "c_mark"
    /\ IF Has("CancelInOneTransaction")
       THEN /\ Go(s, [S(s) EXCEPT !.pc = "c_one", !.todo = Members(S(s).w)])
            /\ UNCHANGED seg
       ELSE /\ seg' = [seg EXCEPT ![S(s).w].marker = TRUE]
            /\ Finish(s, [S(s) EXCEPT !.pc = "c_read"])
    /\ UNCHANGED <<job, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

CancelRead(s) ==
    /\ S(s).pc = "c_read"
    /\ Go(s, [S(s) EXCEPT !.pc = "c_job0", !.todo = Members(S(s).w)])
    /\ UNCHANGED <<dbv, opsLeft>>

CancelJob0(s) ==
    /\ S(s).pc = "c_job0"
    /\ IF S(s).todo = <<>>
       THEN Go(s, Idle)
       ELSE Ask(s, [S(s) EXCEPT !.pc = "c_job1", !.k = Head(S(s).todo), !.todo = Tail(S(s).todo)],
                Head(S(s).todo), RowWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

CancelledWith(k) ==
    [i \in Jobs |-> IF i = k \/ (job[i].ex /\ job[i].parent = k /\ job[i].st = "Awaiting")
                    THEN [job[i] EXCEPT !.st = "Cancelled"] ELSE job[i]]

CancelJob1(s) ==
    /\ S(s).pc = "c_job1"
    /\ LET k == S(s).k IN
         CASE job[k].ex /\ job[k].st \in {"Scheduled", "Awaiting"} /\ Kids(k) # <<>> ->
                /\ Ask(s, [S(s) EXCEPT !.pc = "c_job2"], Head(Kids(k)), RowWrite, TRUE)
                /\ UNCHANGED job
           [] job[k].ex /\ job[k].st \in {"Scheduled", "Awaiting"} ->
                /\ job' = CancelledWith(k)
                /\ Finish(s, [S(s) EXCEPT !.pc = "c_job0"])
           [] job[k].ex /\ job[k].st = "Leased" ->
                /\ job' = [job EXCEPT ![k].creq = TRUE]
                /\ Finish(s, [S(s) EXCEPT !.pc = "c_job0"])
           [] OTHER ->
                /\ Finish(s, [S(s) EXCEPT !.pc = "c_job0"])
                /\ UNCHANGED job
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

CancelJob2(s) ==
    /\ S(s).pc = "c_job2"
    /\ job' = CancelledWith(S(s).k)
    /\ Finish(s, [S(s) EXCEPT !.pc = "c_job0"])
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

\* Mutant: marker and member fan-out in one transaction, members in job-id order.
CancelOne(s) ==
    /\ S(s).pc = "c_one"
    /\ IF S(s).todo = <<>>
       THEN /\ seg' = [seg EXCEPT ![S(s).w].marker = TRUE]
            /\ job' = [i \in Jobs |->
                         IF job[i].ex /\ job[i].seg = S(s).w /\ job[i].st \in {"Scheduled", "Awaiting"}
                         THEN [job[i] EXCEPT !.st = "Cancelled"]
                         ELSE IF job[i].ex /\ job[i].seg = S(s).w /\ job[i].st = "Leased"
                              THEN [job[i] EXCEPT !.creq = TRUE]
                              ELSE job[i]]
            /\ Finish(s, Idle)
       ELSE /\ Ask(s, [S(s) EXCEPT !.todo = Tail(S(s).todo)], Head(S(s).todo), RowWrite, TRUE)
            /\ UNCHANGED <<seg, job>>
    /\ UNCHANGED <<sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

(* ExpireLeases with the 0313 fix: SKIP LOCKED on the job row; a lapsed lease
   with a pending cancel ends Cancelled and cancels its gated children; else
   retry, or dead-letter at MaxAttempts (ExpireLeasesUntracedAsync,
   PostgresJobStore.cs:1412-1556, at main 0b3c06d; the retry, cancel, and
   dead-letter rule is LeaseEnd.Expire in src/BackWave/Storage/LeaseEnd.cs). *)
\* On SQL Server (SqlServerJobStore.cs:1393-1400 and 1460-1485 at 4cbbec94) the UPDLOCK,
\* READPAST read passes a job row that T1 holds in S, and the UPDATE then waits for T1.
StartExpire(s, j) ==
    /\ s \in Operators /\ S(s).op = "idle"
    /\ job[j].ex /\ job[j].st = "Leased" /\ job[j].lapsed
    /\ IF Adapter = "SqlServer" THEN SkipGrantable(s, j)
       ELSE ~\E h \in locks[j] : h[1] # s /\ Conflict(h[2], RowWrite)
    /\ LET rec == [Idle EXCEPT !.op = "expire", !.k = j] IN
         IF Adapter # "SqlServer" \/ ~\E h \in locks[j] : h[1] # s
         THEN /\ locks' = [locks EXCEPT ![j] = @ \cup {<<s, RowWrite>>}]
              /\ sess' = [sess EXCEPT ![s] = [rec EXCEPT !.pc = "e_check"]]
              /\ UNCHANGED queue
         ELSE SkipThenWrite(s, rec, j, "e_check")
    /\ UNCHANGED <<dbv, opsLeft>>

ExpireTarget(k) == CASE job[k].creq /\ ~Has("ExpireIgnoresCancel") -> "Cancelled"
                     [] job[k].att < MaxAttempts -> "Scheduled"
                     [] OTHER -> "DeadLettered"

Expired(k, target) ==
    [i \in Jobs |-> IF i = k THEN [job[i] EXCEPT !.st = target]
                    ELSE IF target # "Scheduled" /\ job[i].ex /\ job[i].parent = k /\ job[i].st = "Awaiting"
                         THEN [job[i] EXCEPT !.st = "Cancelled"]
                         ELSE job[i]]

ExpireCheck(s) ==
    /\ S(s).pc = "e_check"
    /\ LET k == S(s).k
           target == ExpireTarget(k)
       IN CASE ~(job[k].ex /\ job[k].st = "Leased" /\ job[k].lapsed) ->
                 /\ Finish(s, Idle)
                 /\ UNCHANGED <<job, flagCancel>>
            [] target # "Scheduled" /\ Kids(k) # <<>> ->
                 /\ Ask(s, [S(s) EXCEPT !.pc = "e_kids", !.dec = target], Head(Kids(k)), RowWrite, TRUE)
                 /\ UNCHANGED <<job, flagCancel>>
            [] OTHER ->
                 /\ job' = Expired(k, target)
                 /\ flagCancel' = (flagCancel \/ (target = "Scheduled" /\ job[k].creq))
                 /\ Finish(s, Idle)
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, lifted, opsLeft>>

ExpireKids(s) ==
    /\ S(s).pc = "e_kids"
    /\ job' = Expired(S(s).k, S(s).dec)
    /\ Finish(s, Idle)
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

(* The reclaim sweeper (agents-0008): lock the budget row, then the
   reservation row, then CAS Reserved to Reclaimed. Settle and release lock
   the same two rows in the same order, so they are not modeled apart.
   SQL Server (SqlServerJobStore.Budgets.cs at 4cbbec94): a plain scan for
   Reserved reservations whose attempt is not live (:303-310), then per
   reservation CloseCoreAsync (:354-412): a plain read of its keys, the budget
   rows with LockBudgetRows, the reservation row WITH (UPDLOCK, ROWLOCK), then
   the UPDATEs of the budget rows, the reservation, and its lines. The lines
   come after the reservation row in every transaction that writes them (T1,
   close, purge), so the model folds them into V. *)
ReclaimBudget(s) ==
    /\ S(s).pc = "v_budget"
    /\ Ask(s, [S(s) EXCEPT !.pc = IF Has("ReclaimLocksJob") THEN "v_job" ELSE "v_line"], "B", BudgetLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

\* Mutant ReclaimLocksJob: the sweeper locks the reservation's job row after the
\* budget row to read the attempt, against the rank order. On Oracle and SQL Server
\* T1 holds that job row while it waits for the budget row. On SQL Server the
\* mutant reads it WITH (UPDLOCK), as the planted fault does: U passes T1's shared
\* lock, so the cycle closes through a job row write queued behind T1.
ReclaimJob(s) ==
    /\ S(s).pc = "v_job"
    /\ Ask(s, [S(s) EXCEPT !.pc = "v_line"], resv.j, ParentLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

ReclaimLine(s) ==
    /\ S(s).pc = "v_line"
    /\ Ask(s, [S(s) EXCEPT !.pc = "v_commit"], "V", RowWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

ReclaimCommit(s) ==
    /\ S(s).pc = "v_commit"
    /\ resv' = IF resv.ex /\ resv.st = "Reserved" THEN [resv EXCEPT !.st = "Reclaimed"] ELSE resv
    /\ Finish(s, Idle)
    /\ UNCHANGED <<job, seg, sig, hold, bud, claims, flagCancel, lifted, opsLeft>>

(* Scenario Govern, SQL Server (SqlServerJobStore.AgentControls.cs at
   4cbbec94). A lift UPDATEs the epoch row (MoveControlEpochAsync, :323-329)
   and then the control row (:115-123), both X to commit. A wake, a mark, or a
   cancel while the control is active first reads the control row
   WITH (REPEATABLEREAD, ROWLOCK) with lifted_at IS NULL, a shared lock held to
   commit (LockActiveControlAsync, :213-221), and ends ControlEnded when it is
   lifted. The mark then UPDATEs the workflows row's cancel marker (:181-188).
   The wake and the cancel then write job rows as RescheduleAsync and
   CancelJobAsync do, which the model leaves out: their first lock is the
   control row too, and no T1 waits for a session that holds only a control
   row. The apply of a control (epoch X, then an insert of a new key) and the
   job a lift or an apply enqueues are left out as well. *)
LiftEpoch(s) ==
    /\ S(s).pc = "l_epoch"
    /\ Ask(s, [S(s) EXCEPT !.pc = "l_ctrl"], "E", "X", TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

LiftCtrl(s) ==
    /\ S(s).pc = "l_ctrl"
    /\ Ask(s, [S(s) EXCEPT !.pc = "l_commit"], "K", "X", TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

LiftCommit(s) ==
    /\ S(s).pc = "l_commit"
    /\ lifted' = TRUE
    /\ Finish(s, Idle)
    /\ UNCHANGED <<job, seg, sig, hold, bud, resv, claims, flagCancel, opsLeft>>

MarkActiveCtrl(s) ==
    /\ S(s).pc = "m_ctrl"
    /\ Ask(s, [S(s) EXCEPT !.pc = "m_check"], "K", "S", TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

MarkActiveCheck(s) ==
    /\ S(s).pc = "m_check"
    /\ IF lifted \/ ~seg[S(s).w].ex
       THEN Finish(s, Idle)  \* ControlEnded, or nothing to mark
       ELSE Ask(s, [S(s) EXCEPT !.pc = "m_commit"], S(s).w, MarkWrite, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

MarkActiveCommit(s) ==
    /\ S(s).pc = "m_commit"
    /\ seg' = [seg EXCEPT ![S(s).w].marker = TRUE]
    /\ Finish(s, Idle)
    /\ UNCHANGED <<job, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

(* A run-scoped budget set with a job whose parent is N (SetBudgetAsync,
   SqlServerJobStore.Budgets.cs:433-542 at 4cbbec94): the inbox take as
   lockFirst, then the run's current segment, read through the continuations
   and locked WITH (REPEATABLEREAD, ROWLOCK) to commit, then the job's parents
   WITH (UPDLOCK, ROWLOCK) in id order, then the budget row WITH (UPDLOCK,
   ROWLOCK), inserted when absent. The job's enqueue after it locks the parents
   again and inserts a new key, and the budget's terms are not modeled, so the
   set changes no modeled row. Mutant SetParentsAfterBudget locks the budget
   row before the parents. *)
SetInbox(s) ==
    /\ S(s).pc = "b_inbox"
    /\ Ask(s, [S(s) EXCEPT !.pc = "b_seg", !.w = CurrentSeg], "I", RunLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

SetSeg(s) ==
    /\ S(s).pc = "b_seg"
    /\ Ask(s, [S(s) EXCEPT !.pc = "b_check"], S(s).w, "S", TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

SetCheck(s) ==
    /\ S(s).pc = "b_check"
    /\ IF ~seg[S(s).w].ex
       THEN Finish(s, Idle)  \* NotFound
       ELSE Go(s, [S(s) EXCEPT !.pc = "b_lock",
                     !.todo = IF Has("SetParentsAfterBudget") THEN <<"B", "N">> ELSE <<"N", "B">>])
    /\ UNCHANGED <<dbv, opsLeft>>

SetLock(s) ==
    /\ S(s).pc = "b_lock"
    /\ IF S(s).todo = <<>>
       THEN Finish(s, Idle)
       ELSE Ask(s, [S(s) EXCEPT !.todo = Tail(S(s).todo)], Head(S(s).todo),
                IF Head(S(s).todo) = "B" THEN BudgetLock ELSE ParentLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

(* Purge (PurgeTerminalAsync, PostgresJobStore.cs:3196-3256 at 2612754):
   statement 1 deletes the jobs of drained workflows, FOR UPDATE SKIP LOCKED;
   statement 2, its own transaction, deletes the workflows rows with no jobs.
   The design (issue 0350) has statement 2 lock each candidate workflows row
   first, then check for jobs in a new statement, and skip the row when a job
   is there. For a run segment it locks the run's inbox row before the
   workflows row (mutant PurgeNoInboxLock leaves it out). The real statement 2 is one DELETE ... WHERE NOT EXISTS (jobs):
   under READ COMMITTED it evaluates NOT EXISTS before it waits on the row
   lock and deletes the row anyway (mutant PurgeAsIs, Postgres measured by
   the 0337 review gate). Purge then deletes the segment's run-scoped budget
   row and reservation line itself, in the reclaim's order (issue 0330),
   then the workflows row, which cascades to the signals and holds. Mutant
   PurgeByCascade leaves the budget row and the reservation line to the
   cascade, after the signals: reservation lines, then the budget row. *)

PurgeJobs(s) ==
    /\ S(s).pc = "u_jobs"
    /\ job' = [j \in Jobs |->
                 IF job[j].ex /\ Drained(job[j].seg) /\ ~\E h \in locks[j] : h[1] # s /\ Conflict(h[2], Del)
                 THEN [job[j] EXCEPT !.ex = FALSE] ELSE job[j]]
    /\ Go(s, [S(s) EXCEPT !.pc = "u_wf"])
    /\ UNCHANGED <<seg, sig, hold, bud, resv, claims, flagCancel, lifted, opsLeft>>

NoJobsIn(w) == ~\E j \in Jobs : job[j].ex /\ job[j].seg = w

PurgeWf(s) ==
    /\ S(s).pc = "u_wf"
    /\ LET empty == {w \in Segs : seg[w].ex /\ NoJobsIn(w)} IN
         IF empty = {}
         THEN Go(s, Idle)
         ELSE \E w \in empty : Go(s, [S(s) EXCEPT !.pc = "u_inbox", !.w = w])
    /\ UNCHANGED <<dbv, opsLeft>>

\* The run's inbox row before the segment row, as every run transaction does.
\* Mutant PurgeNoInboxLock starts at the segment row; PurgeAsIs, the Core
\* statement, knows no inbox row.
PurgeInbox(s) ==
    /\ S(s).pc = "u_inbox"
    /\ IF Has("PurgeNoInboxLock") \/ Has("PurgeAsIs")
       THEN Go(s, [S(s) EXCEPT !.pc = "u_lock"])
       ELSE Ask(s, [S(s) EXCEPT !.pc = "u_lock"], RunRow(S(s).w), PurgeInboxLock, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

PurgeLock(s) ==
    /\ S(s).pc = "u_lock"
    /\ Ask(s, [S(s) EXCEPT !.pc = "u_check"], S(s).w, IF Has("PurgeAsIs") THEN Del ELSE PurgeLockMode, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

\* The new statement after the lock. PurgeAsIs has no such statement: its
\* NOT EXISTS was read before the wait.
PurgeCheck(s) ==
    /\ S(s).pc = "u_check"
    /\ LET w == S(s).w
           own == IF Has("PurgeByCascade") THEN <<>>
                  ELSE (IF bud.ex /\ bud.seg = w THEN <<"B">> ELSE <<>>)
                       \o (IF resv.ex /\ resv.seg = w THEN <<"V">> ELSE <<>>)
       IN IF ~seg[w].ex \/ (~NoJobsIn(w) /\ ~Has("PurgeAsIs"))
          THEN Finish(s, Idle)
          ELSE Go(s, [S(s) EXCEPT !.pc = "u_own", !.todo = own])
    /\ UNCHANGED <<dbv, opsLeft>>

PurgeOwn(s) ==
    /\ S(s).pc = "u_own"
    /\ IF S(s).todo = <<>>
       THEN Ask(s, [S(s) EXCEPT !.pc = "u_casc0"], S(s).w, Del, TRUE)
       ELSE Ask(s, [S(s) EXCEPT !.todo = Tail(S(s).todo)], Head(S(s).todo), Del, TRUE)
    /\ UNCHANGED <<dbv, opsLeft>>

PurgeCasc0(s) ==
    /\ S(s).pc = "u_casc0"
    /\ LET w == S(s).w IN
         Go(s, [S(s) EXCEPT !.pc = "u_casc",
                  !.todo = InOrder(SigOrder, {g \in Sigs : sig[g].ex /\ sig[g].seg = w})
                           \o (IF Has("PurgeByCascade") /\ resv.ex /\ resv.seg = w THEN <<"V">> ELSE <<>>)
                           \o (IF Has("PurgeByCascade") /\ bud.ex /\ bud.seg = w THEN <<"B">> ELSE <<>>)])
    /\ UNCHANGED <<dbv, opsLeft>>

PurgeCasc(s) ==
    /\ S(s).pc = "u_casc"
    /\ LET w == S(s).w IN
         IF S(s).todo = <<>>
         THEN /\ seg' = [seg EXCEPT ![w].ex = FALSE]
              /\ sig' = [g \in Sigs |-> IF sig[g].ex /\ sig[g].seg = w THEN [sig[g] EXCEPT !.ex = FALSE] ELSE sig[g]]
              /\ bud' = IF bud.ex /\ bud.seg = w THEN [bud EXCEPT !.ex = FALSE] ELSE bud
              /\ resv' = IF resv.ex /\ resv.seg = w THEN [resv EXCEPT !.ex = FALSE] ELSE resv
              /\ Finish(s, Idle)
         ELSE /\ Ask(s, [S(s) EXCEPT !.todo = Tail(S(s).todo)], Head(S(s).todo), Del, TRUE)
              /\ UNCHANGED <<seg, sig, bud, resv>>
    /\ UNCHANGED <<job, hold, claims, flagCancel, lifted, opsLeft>>

-----------------------------------------------------------------------------
Step(s) ==
    \/ Acquire(s)
    \/ DecideBegin(s) \/ DecideCheck(s) \/ DecideMark(s) \/ DecideClaim(s) \/ DecideHold1(s)
    \/ DecideHold2(s)
    \/ T1Epoch(s) \/ T1EpochLate(s)
    \/ T1Begin(s) \/ T1Job(s) \/ T1Budget(s) \/ T1Live(s) \/ T1Fk(s) \/ T1Fk2(s) \/ T1Commit(s)
    \/ AppendBegin(s) \/ AppendCheck(s) \/ AppendIns(s) \/ AppendFk(s) \/ AppendCommit(s)
    \/ OutBegin(s) \/ OutFence(s) \/ OutKids(s)
    \/ ContBegin(s) \/ ContMark(s) \/ ContCheck(s) \/ ContRoot(s) \/ ContMove(s) \/ ContCommit(s)
    \/ PostRead(s) \/ PostCallerAppend(s) \/ PostCallerMember(s) \/ PostRun(s) \/ PostCheck(s)
    \/ PostWake(s) \/ PostIns(s) \/ PostFk(s) \/ PostCommit(s)
    \/ RelRead(s) \/ RelCommit(s)
    \/ CancelLock(s) \/ CancelMark(s) \/ CancelRead(s) \/ CancelJob0(s) \/ CancelJob1(s)
    \/ CancelJob2(s) \/ CancelOne(s)
    \/ ExpireCheck(s) \/ ExpireKids(s)
    \/ ReclaimBudget(s) \/ ReclaimJob(s) \/ ReclaimLine(s) \/ ReclaimCommit(s)
    \/ LiftEpoch(s) \/ LiftCtrl(s) \/ LiftCommit(s)
    \/ MarkActiveCtrl(s) \/ MarkActiveCheck(s) \/ MarkActiveCommit(s)
    \/ SetInbox(s) \/ SetSeg(s) \/ SetCheck(s) \/ SetLock(s)
    \/ PurgeJobs(s) \/ PurgeWf(s) \/ PurgeInbox(s) \/ PurgeLock(s) \/ PurgeCheck(s) \/ PurgeOwn(s) \/ PurgeCasc0(s)
    \/ PurgeCasc(s)
    \/ Crash(s)
    \/ ClaimWait(s)
    \/ \E j \in Jobs : Claim(s, j) \/ StartExpire(s, j)
    \/ \E o \in opsLeft : StartOp(s, o)

Next == \/ \E s \in Sessions : Step(s)
        \/ \E j \in Jobs : Lapse(j)

Spec == Init /\ [][Next]_vars

\* The operator sessions start idle and run the same code, so swapping them maps
\* a behavior to a behavior.
OperatorSymmetry == Permutations(Operators)

-----------------------------------------------------------------------------
(* Properties *)

\* s waits for t: t holds a conflicting lock on the row s asks for, or, on
\* SQL Server, t asked earlier for a conflicting mode on that row.
WaitsFor(s, t) ==
    /\ s # t
    /\ S(s).pc = "acq"
    /\ LET w == S(s).want IN
         \/ \E h \in locks[w.row] : h[1] = t /\ Conflict(h[2], w.mode)
         \/ Queued(s, t, w.row, w.mode)

RECURSIVE Reach(_, _)
Reach(s, n) == IF n = 0 THEN {}
               ELSE LET nx == {t \in Sessions : WaitsFor(s, t)} IN nx \cup UNION {Reach(t, n - 1) : t \in nx}

\* No cycle of sessions that wait for each other.
NoDeadlock == \A s \in Sessions : s \notin Reach(s, Cardinality(Sessions))

\* A slot has one decision: at most one claimed signal, and never a claim and a hold.
OneDecisionPerSlot ==
    \A j \in Jobs : Cardinality({g \in Sigs : sig[g].ex /\ sig[g].by = j}) + (IF hold[j] THEN 1 ELSE 0) <= 1

\* A signal is claimed by at most one slot over the whole history, so a claim
\* that overwrites another slot's consumed_by fails it.
SignalConsumedOnce == \A g \in Sigs : Cardinality({c \in claims : c[1] = g}) <= 1

\* Every job, signal, reservation line, and run-scoped budget row points at
\* a segment that exists (issue 0350).
RowsHaveSegment ==
    /\ \A j \in Jobs : job[j].ex => seg[job[j].seg].ex
    /\ \A g \in Sigs : sig[g].ex => seg[sig[g].seg].ex
    /\ resv.ex => seg[resv.seg].ex
    /\ bud.ex => seg[bud.seg].ex

\* A segment that has a continue successor runs nothing but its roll-over slot,
\* and the run has one segment without a successor.
Continued(w) == w = "W1" /\ (seg["W2"].ex \/ seg["W3"].ex)
AtMostOneLiveSegment ==
    /\ Cardinality({w \in Segs : seg[w].ex /\ ~Continued(w)}) <= 1
    /\ \A j \in Jobs : (job[j].ex /\ Continued(job[j].seg) /\ NonTerminal(job[j].st)) => job[j].kind = "rollover"

\* No commit adds live work after a cancel marker: an append into a marked
\* segment, a new segment from a marked one, or a retry of a cancel-requested job.
NoAppendAfterCancel == ~flagCancel

\* A Wait hold never sleeps while its segment has a pending signal.
NoLostWakeup ==
    \A k \in Jobs : (job[k].ex /\ job[k].kind = "hold" /\ NonTerminal(job[k].st) /\ job[k].due = "far")
        => Pending(job[k].seg) = {}

\* An unconsumed signal never stays in a segment that has a successor.
NoStrandedSignal == \A g \in Sigs : (sig[g].ex /\ sig[g].by = None) => ~Continued(sig[g].seg)

\* A held signal post or hold release never blocks the marker read or the
\* foreign-key check of an append, the hold successor's append included
\* (0340-0342 acceptance). The locks that the caller's own append took in the
\* post's transaction (cw, and a tagged request) are not the post's.
PostBlocks(s, t) ==
    LET w == S(s).want IN
    \/ \E h \in locks[w.row] : h[1] = t /\ Conflict(h[2], w.mode) /\ <<w.row, h[2]>> \notin S(t).cw
    \/ Queued(s, t, w.row, w.mode) /\ ~S(t).want.tag

PostDoesNotBlockAppend ==
    \A s \in Workers :
        (S(s).pc = "acq" /\ S(s).want.next \in {"a_check", "a_commit", "d_mark"})
            => ~\E t \in Operators : /\ s # t
                                      /\ S(t).op \in {"post_g1", "post_g2", "release"}
                                      /\ PostBlocks(s, t)

=============================================================================
