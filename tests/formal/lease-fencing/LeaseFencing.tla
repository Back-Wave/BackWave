---------------------------- MODULE LeaseFencing ----------------------------
(***************************************************************************)
(* Lease fencing in the BackWave SQL adapters (Postgres, SQL Server,       *)
(* Oracle), at the grain of one SQL statement or one row lock.             *)
(*                                                                         *)
(* Each step is one atomic unit of the adapter code:                       *)
(*                                                                         *)
(*  - "Begin" takes the statement snapshot. It picks the candidate rows    *)
(*    with the predicate that the statement evaluates on that snapshot.    *)
(*  - "Lock" visits one candidate row. A row that another session holds is *)
(*    skipped (SKIP LOCKED, READPAST) or waited on (plain FOR UPDATE,      *)
(*    UPDLOCK, UPDATE). An unlocked row is re-checked on its latest        *)
(*    committed version with the predicate that the adapter re-checks      *)
(*    (see the isolation rules), then locked or dropped.                   *)
(*  - "Commit" writes every locked row and releases the locks. Rows stay   *)
(*    locked from Lock to Commit, so the later statements of a             *)
(*    transaction that write by id see the same row the lock saw, and the *)
(*    write can wait until the commit with no loss.                        *)
(*  - A single fenced UPDATE of one row is one step. It waits for the row  *)
(*    lock and evaluates its WHERE on the latest committed row.            *)
(*                                                                         *)
(* A multi-row statement locks its rows one at a time and commits once.    *)
(* The model visits the rows in any order and, for the single UPDATEs      *)
(* (heartbeat, outcome), one row per statement. That reaches every state   *)
(* the multi-row form reaches.                                             *)
(*                                                                         *)
(* Isolation rules (READ COMMITTED on all three):                          *)
(*  - Postgres: each statement has its own snapshot. FOR UPDATE on a row   *)
(*    that changed after the snapshot re-checks the whole WHERE of that    *)
(*    query level on the latest version (EvalPlanQual). An UPDATE joined   *)
(*    to a CTE re-checks only the join. Every CTE of one statement reads   *)
(*    that statement's snapshot. A command of several statements runs as   *)
(*    one implicit transaction, and each statement takes a new snapshot.   *)
(*    FOR NO KEY UPDATE conflicts with every row lock and row write in     *)
(*    the model.                                                           *)
(*  - SQL Server runs with READ_COMMITTED_SNAPSHOT ON                      *)
(*    (src/BackWave.SqlServer/SqlServerMigrator.cs:260). A plain SELECT    *)
(*    reads the row versions of its statement. An UPDLOCK read and the     *)
(*    target rows of an UPDATE read the latest committed row under a U     *)
(*    lock, so they have no snapshot to go stale. Begin picks the rows     *)
(*    that qualify when the read starts; a row that starts to qualify      *)
(*    later is left to the next read, which makes the same lock-time test. *)
(*  - Oracle: each statement has its own snapshot. FOR UPDATE SKIP LOCKED  *)
(*    skips a row that another session holds. It also skips a row when a   *)
(*    column that the locking query level reads (its select list, WHERE,   *)
(*    or ORDER BY) changed after the snapshot. When only other columns     *)
(*    changed, also columns that only a subquery reads, it locks the row   *)
(*    and returns its latest values. It does not restart. Measured on      *)
(*    Oracle XE 21.3 and Oracle Free 23.26 by oracle-skip-locked-probe.sh; *)
(*    inferred for 19c. The model compares values, so a write that leaves  *)
(*    those columns as they were counts as no change. That only lets the   *)
(*    model lock more rows than Oracle does. A plain FOR UPDATE            *)
(*    waits and then re-checks the predicates of its own query level on    *)
(*    the latest version. Every plain FOR UPDATE in the model has all its  *)
(*    predicates at that level.                                            *)
(*                                                                         *)
(* Sync commit: the last commit that changed this file. Line numbers       *)
(* cite the code at that commit.                                           *)
(***************************************************************************)
EXTENDS Integers, FiniteSets, Sequences, TLC

CONSTANTS
    Adapter,
    Mutants,
    Jobs,
    SessionCount,
    MaxAttempts,
    LeaseTicks,
    MaxTime,
    MaxNowLag,
    ReportPaths,
    TransitionCap,
    CancelRequests

ASSUME Adapter \in {"Postgres", "SqlServer", "Oracle"}
ASSUME Mutants \subseteq {"OwnerOnlyFence", "ClaimNoDueRecheck", "ClaimNoOuterDue",
                          "RelinquishNoLeasedCheck", "OutcomeKeepsOwner", "ClaimNoLock",
                          "ExpireNoOuterWhere", "ExpireNoOuterOrder", "OrdinalFromSnapshot",
                          "NoWindowCheck", "LegacyWriterNoBridge", "ExpireIgnoresCancel",
                          "RelinquishIgnoresCancel", "OutcomeIgnoresCancel",
                          "BatchCancelBeforeLock", "CancelNoLock",
                          "SuccessKeepsCancel"}
ASSUME ReportPaths \subseteq {"Single", "Batch"} /\ ReportPaths # {}
ASSUME LeaseTicks >= 1
ASSUME TransitionCap >= 1
ASSUME CancelRequests \in BOOLEAN

Scheduled == 0
Leased == 2
Succeeded == 3
Cancelled == 4
DeadLettered == 5
Terminal == {Succeeded, Cancelled, DeadLettered}

NoOwner == "none"
NotTerminal == -1
NoExpiry == 0
NoSession == 0
Sessions == 1..SessionCount
Workers == {"w1", "w2"}
WorkerOf(s) == IF s % 2 = 1 THEN "w1" ELSE "w2"
Has(m) == m \in Mutants

Idle == [op |-> "Idle", at |-> 0, todo |-> {}, held |-> {}, job |-> "none", att |-> 0, kind |-> "none",
         lockLevelSnap |-> [j \in {} |-> NoExpiry], form |-> "none", snap |-> [j \in {} |-> NoExpiry],
         cancelSeen |-> {}]

VARIABLES
    now,
    row,
    lockOf,
    sess,
    unreported,
    liveLeases,
    firstTerminal,
    brokenRules

vars == <<now, row, lockOf, sess, unreported, liveLeases, firstTerminal, brokenRules>>

-----------------------------------------------------------------------------

Max(a, b) == IF a > b THEN a ELSE b
CallTimes == Max(0, now - MaxNowLag)..now
Free(j, s) == lockOf[j] \in {NoSession, s}
Release(s) == [j \in Jobs |-> IF lockOf[j] = s THEN NoSession ELSE lockOf[j]]
Lapsed(r, at) == r.expiry # NoExpiry /\ r.expiry <= at
Unlapsed(r, at) == r.expiry # NoExpiry /\ r.expiry > at

EndLease(j) == IF row[j].state = Leased
               THEN liveLeases[j] \ {<<row[j].owner, row[j].attempt>>}
               ELSE liveLeases[j]
NoteTerminal(j, st) == IF firstTerminal[j] = NotTerminal /\ st \in Terminal THEN st ELSE firstTerminal[j]
Check(ok, rule) == IF ok THEN {} ELSE {rule}

LockRow(s, j, mode, recheckPasses) ==
    /\ j \in sess[s].todo
    /\ IF ~Free(j, s)
         THEN /\ mode = "skip"
              /\ sess' = [sess EXCEPT ![s].todo = @ \ {j}]
              /\ UNCHANGED lockOf
         ELSE IF recheckPasses
                THEN /\ lockOf' = [lockOf EXCEPT ![j] = s]
                     /\ sess' = [sess EXCEPT ![s].todo = @ \ {j}, ![s].held = @ \cup {j}]
                ELSE /\ sess' = [sess EXCEPT ![s].todo = @ \ {j}]
                     /\ UNCHANGED lockOf

\* The claim selects every column but output (JobColumns,
\* OracleJobStore.cs:4306-4309). output is written only with a Success state.
\* The sweep selects attempt and cancel_requested, filters on state and
\* lease_expiry in its outer WHERE, and orders by lease_expiry (1530, 1531, 1538).
ExpireLockCols ==
    {"attempt", "cancel"}
    \cup (IF Has("ExpireNoOuterWhere") THEN {} ELSE {"state", "expiry"})
    \cup (IF Has("ExpireNoOuterOrder") THEN {} ELSE {"expiry"})

LockLevelCols(op, r) ==
    CASE op = "Claim" -> r
      [] op = "Expire" -> [c \in ExpireLockCols |-> r[c]]

Begin(s, op, at, P, form) ==
    sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = op, !.at = at, !.todo = P, !.form = form,
                                 !.lockLevelSnap = IF Adapter = "Oracle"
                                          THEN [j \in P |-> LockLevelCols(op, row[j])]
                                          ELSE @,
                                 !.snap = IF form = "OneStatement" THEN [j \in P |-> row[j]] ELSE @]]

SnapshotCurrent(s, j) == LockLevelCols(sess[s].op, row[j]) = sess[s].lockLevelSnap[j]

Finish(s) == /\ lockOf' = Release(s)
             /\ sess' = [sess EXCEPT ![s] = Idle]

-----------------------------------------------------------------------------
(* The Transition Log of a job, as row[j].log: the ordinals of its live
   job_transitions rows in commit order. Every writer of a transition
   holds the job row lock when it inserts, so the commit order of one
   job's rows is also their position order. The enqueue wrote ordinal 0.
   A writer appends MAX(ordinal) + 1 and deletes the rows it sees at or
   below the new ordinal minus TransitionCap (TransitionLogCtes,
   PostgresJobStore.cs:672-692). The model names a row by its ordinal.

   Every writer except the Postgres one-statement claim reads the log in
   a statement after its row lock, so it reads the latest committed log
   (the transaction claim and RecordTransitionsBatchAsync, the outcome
   command's second statement, and the SQL Server and Oracle recorders).
   Record models that writer.

   row[j].counter is a per-job "last ordinal" column that the code does
   not have. Only LegacyWriterNoBridge uses it, so it stays 0 otherwise. *)

LogRange(log) == {log[i] : i \in DOMAIN log}
MaxOrd(log) == IF log = <<>> THEN -1
               ELSE CHOOSE m \in LogRange(log) : \A e \in LogRange(log) : e <= m

\* Session 2 is a node of release N-1 under LegacyWriterNoBridge: it writes
\* MAX + 1 and leaves the counter as it was.
Legacy(s) == Has("LegacyWriterNoBridge") /\ s = 2

LogAppend(s, r, ord, seen) ==
    [r EXCEPT !.log = SelectSeq(@, LAMBDA e : ~(e \in seen /\ e <= ord - TransitionCap)) \o <<ord>>,
              !.counter = IF Has("LegacyWriterNoBridge") /\ ~Legacy(s) THEN ord ELSE @]

Record(s, r) == LogAppend(s, r, MaxOrd(r.log) + 1, LogRange(r.log))

-----------------------------------------------------------------------------
(* Postgres  PostgresJobStore.cs:633-661 (ClaimCandidates, ClaimUpdate)
     WITH candidates AS (SELECT ... WHERE state = 0 AND due_time <= @now
                         ... FOR UPDATE SKIP LOCKED)
     UPDATE ... SET state = 2, attempt = j.attempt + 1, ... FROM candidates
     ClaimUntracedAsync (from 487) runs it in one of two forms (503-510):
     an autocommit statement whose later CTEs also append and prune the
     Leased transitions (107-113, ClaimInOneStatementAsync from 535), or
     a transaction with the transition insert as a second statement (625-628,
     ClaimInTransactionAsync from 559).
     The one-statement form reads the log from its snapshot. Its UPDATE
     writes only a locked row whose xmin its snapshot sees, and skips the
     others; the caller then claims the rest in the transaction form, which
     the model reaches as a new ClaimBegin.
     Every transition writer updates the job row, so the model compares
     the row values; a write that leaves the values as they were counts as
     no change, which only lets the filter pass more often than xmin does.
     Begin = the statement snapshot; Lock = SKIP LOCKED with the
     EvalPlanQual re-check of state and due_time; Commit = the xmin filter,
     the UPDATE and the log write, and the commit.
   SQL Server  SqlServerJobStore.cs:567-586 (ClaimQueueAsync, from 495)
     INSERT INTO @batch SELECT ... WITH (UPDLOCK, READPAST, ROWLOCK)
       WHERE state = 0 AND due_time <= @now;
     UPDATE j ... FROM @batch c INNER LOOP JOIN backwave.jobs j
     The UPDLOCK read tests each row on its latest committed version when
     it reaches it; Lock makes that test.
   Oracle  OracleJobStore.cs:597-608, 629-640, 648-653 (ClaimUntracedAsync, from 514)
     SELECT ... WHERE state = 0 AND due_time <= :now AND job_id IN (
       SELECT ... WHERE state = 0 AND due_time <= :now ... ROWNUM <= :take)
     FOR UPDATE SKIP LOCKED;  then the C# row checks halt on a locked row
     that is not Scheduled or not due;  then UPDATE ... WHERE job_id IN (...)
     Begin = the subquery on the snapshot; Lock = SKIP LOCKED, which skips a
     row when a selected column changed after the snapshot, then the outer
     predicates and the C# checks on the row it locked. *)

ClaimPick(at) == {j \in Jobs : row[j].state = Scheduled /\ row[j].due <= at}

ClaimMode == IF Has("ClaimNoLock") THEN "wait" ELSE "skip"

ClaimRecheck(s, j, at) ==
    CASE Has("ClaimNoLock") -> TRUE
      [] ~Has("ClaimNoLock") /\ Adapter = "Oracle" ->
            /\ SnapshotCurrent(s, j)
            /\ row[j].state = Scheduled
            /\ (row[j].due <= at \/ Has("ClaimNoDueRecheck") \/ Has("ClaimNoOuterDue"))
      [] OTHER -> row[j].state = Scheduled /\ row[j].due <= at

\* The Oracle C# checks on the row the locking read returned
\* (OracleJobStore.cs:629-640).
ClaimHalts(j, at) ==
    /\ Adapter = "Oracle" /\ ~Has("ClaimNoLock")
    /\ \/ row[j].state # Scheduled
       \/ ~Has("ClaimNoDueRecheck") /\ row[j].due > at

ClaimForms(s) ==
    IF Adapter = "Postgres" /\ ~Legacy(s) THEN {"OneStatement", "Transaction"} ELSE {"Transaction"}

ClaimBegin(s) ==
    /\ sess[s].op = "Idle"
    /\ \E at \in CallTimes, form \in ClaimForms(s) :
         /\ ClaimPick(at) # {}
         /\ Begin(s, "Claim", at, ClaimPick(at), form)
    /\ UNCHANGED <<now, row, lockOf, unreported, liveLeases, firstTerminal, brokenRules>>

ClaimLock(s) ==
    /\ sess[s].op = "Claim"
    /\ \E j \in sess[s].todo :
         IF Free(j, s) /\ ClaimRecheck(s, j, sess[s].at) /\ ClaimHalts(j, sess[s].at)
         THEN /\ brokenRules' = brokenRules \cup {"NoHalt"}
              /\ Finish(s)
         ELSE /\ LockRow(s, j, ClaimMode, ClaimRecheck(s, j, sess[s].at))
              /\ UNCHANGED brokenRules
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal>>

(* The one-statement form under each mutant:
     OrdinalFromSnapshot  no filter; a collision rolls the statement back,
                          as the catch before the gate did.
     NoWindowCheck        no filter; the ordinal comes from the locked row,
                          as a per-job counter would give it; the prune
                          still reads the snapshot.
     LegacyWriterNoBridge the filter and the ordinal use the counter, which
                          the release N-1 node does not move. *)
OneStatementSkips(s, j) ==
    /\ ~Has("OrdinalFromSnapshot") /\ ~Has("NoWindowCheck")
    /\ IF Has("LegacyWriterNoBridge")
       THEN row[j].counter # sess[s].snap[j].counter
       ELSE row[j] # sess[s].snap[j]

OneStatementOrdinal(s, j) ==
    CASE Has("NoWindowCheck") -> MaxOrd(row[j].log) + 1
      [] Has("LegacyWriterNoBridge") -> row[j].counter + 1
      [] OTHER -> MaxOrd(sess[s].snap[j].log) + 1

Leases(s, r, at) ==
    [r EXCEPT !.state = Leased, !.attempt = r.attempt + 1, !.owner = WorkerOf(s), !.expiry = at + LeaseTicks]

ClaimCommit(s) ==
    /\ sess[s].op = "Claim"
    /\ sess[s].todo = {}
    /\ LET me == sess[s]
           w == WorkerOf(s)
           H == me.held
           oneStatement == me.form = "OneStatement"
           W == IF oneStatement THEN {j \in H : ~OneStatementSkips(s, j)} ELSE H
           collides == oneStatement /\ \E j \in W : OneStatementOrdinal(s, j) \in LogRange(row[j].log)
           writes == ~collides
       IN /\ row' = [j \in Jobs |->
                       IF j \in W /\ writes
                       THEN IF oneStatement
                            THEN LogAppend(s, Leases(s, row[j], me.at), OneStatementOrdinal(s, j),
                                        LogRange(me.snap[j].log))
                            ELSE Record(s, Leases(s, row[j], me.at))
                       ELSE row[j]]
          /\ unreported' = IF writes
                           THEN [unreported EXCEPT ![w] = @ \cup {<<j, row[j].attempt + 1>> : j \in W}]
                           ELSE unreported
          /\ liveLeases' = [j \in Jobs |->
                        IF j \in W /\ writes THEN liveLeases[j] \cup {<<w, row[j].attempt + 1>>} ELSE liveLeases[j]]
          /\ brokenRules' = brokenRules
                \cup Check(~writes \/ \A j \in W : row[j].due <= me.at, "ClaimOnlyDue")
                \cup Check(~collides \/ Has("OrdinalFromSnapshot"), "OrdinalCollision")
    /\ Finish(s)
    /\ UNCHANGED <<now, firstTerminal>>

-----------------------------------------------------------------------------
(* Single path, all adapters: one fenced UPDATE of one row.
     Postgres  PostgresJobStore.cs:906-909 (ReportOutcomeUntracedAsync, from 831)
     SQL Server  SqlServerJobStore.cs:863-866 (ReportOutcomeUntracedAsync, from 785)
     Oracle  OracleJobStore.cs:946-948 (ReportOutcomeUntracedAsync, from 867)
     WHERE job_id = @id AND state = 2 AND lease_owner = @worker
       AND attempt = @attempt AND lease_expiry > @now
   Batch path (ReportOutcomesAsync):
     Postgres  PostgresJobStore.cs:1121-1129, 1141-1145, 1157-1167,
       1173-1181, 1185-1201 (OutcomeCommandSql; ReportOutcomesUntracedAsync
       from 971 runs it as one implicit transaction, 1082, or inside a
       transaction, 1203):
       SELECT ... FROM jobs j, unnest(...) d WHERE <fence without
         lease_expiry > @now> ORDER BY j.job_id FOR NO KEY UPDATE OF j;
       WITH d AS (SELECT ... j.cancel_requested ... FROM unnest(...)
                  JOIN jobs j), gate AS (...),
         written AS (UPDATE jobs j ... FROM d, gate
                     WHERE NOT gate.gated AND <fence>), <transitions> ...
       Lock = the waiting lock with the EvalPlanQual re-check of its
       predicate; a row that fails it stays unlocked and the command goes
       on. The model leaves such a row unlocked, which only allows more
       orders. The lock takes a row whose lease has lapsed at @now too, so
       every row the write matches is one the command holds.
       Commit = the UPDATE on a snapshot taken after the locks, its fence
       on the latest row, and the commit. The transaction form commits
       after the output, tag, and latch statements, which the model does
       not have. A write the gate holds back is a Rollback; the caller
       then reports the batch again in the transaction form.
     SQL Server  SqlServerJobStore.cs:1019-1048 (from 929):
       INSERT INTO @batch ... INNER LOOP JOIN jobs j WITH (UPDLOCK, ROWLOCK)
         WHERE <fence>;   UPDATE j ... FROM @batch d INNER LOOP JOIN jobs j
       Lock = the U-locked fence read; Commit = the unfenced UPDATE.
     Oracle  OracleJobStore.cs:1085-1087, 1118-1120, 1144-1167
       (ReportOutcomesUntracedAsync, from 1013):
       SELECT ... cancel_requested ... WHERE job_id IN (...) AND state = 2
         AND lease_expiry > :now FOR UPDATE;  the C# verdict on owner and
       attempt;  MERGE ... WHEN MATCHED ... WHERE <fence>.  Lock = the FOR
       UPDATE read; Commit = the MERGE with its fence, on the locked row.
   A Failure goes back to Scheduled with due = @now (zero backoff), or to
   DeadLettered at the ceiling (NodeDriver.cs:174-176 decides from the run's
   attempt). Every applied outcome clears cancel_requested, because the
   lease ends. A Failure reads the flag of the row it writes and, with it
   set, writes Cancelled, whatever the Core asked for (LeaseEnd.Fail and
   LeaseEnd.FailedWithACancel). The single UPDATE reads it in its SET, on
   the row it writes (Postgres 870-890, SQL Server 825-845, Oracle
   905-925). The Postgres batch reads it in the d CTE of the write
   statement, whose snapshot follows the row locks. The SQL Server batch
   reads it in the U-locked fence read (1019-1033). The Oracle batch reads
   it in its FOR UPDATE read, and the C# verdict sends a Failure row read
   with the flag set to the MERGE as Cancelled (1085-1087, 1118-1120).
   Every row the batch writes is locked from that read to the write. On
   Postgres this holds because the lock statement leaves out the expiry
   check: a row that lapsed at the lock and is renewed before the write by
   the same worker's heartbeat on another connection is locked too. The model has one session per worker, so it
   cannot reach that renewal; PostgresOutcomeHeartbeatCancelRaceTests runs
   it on a real database. So the value is that of the latest committed row
   when the write runs, which ReportCommit passes to ApplyOutcome. The mutant
   BatchCancelBeforeLock reads the flag in ReportRead, a read without a row
   lock before ReportLock, so a cancel can commit between the read and the
   lock. The mutant SuccessKeepsCancel clears the flag only on a Cancelled
   write, as the code was at 60036d9, so a Succeeded row keeps it. *)

Kinds == {"Succeeded", "Failure"}

OutcomeState(kind, a, cancelRead) ==
    CASE kind = "Succeeded" -> Succeeded
      [] cancelRead -> Cancelled
      [] a >= MaxAttempts -> DeadLettered
      [] OTHER -> Scheduled

Fence(r, w, a, at) ==
    /\ r.state = Leased
    /\ r.owner = w
    /\ (r.attempt = a \/ Has("OwnerOnlyFence"))
    /\ Unlapsed(r, at)

ContractFence(r, w, a, at) ==
    r.state = Leased /\ r.owner = w /\ r.attempt = a /\ Unlapsed(r, at)

ApplyOutcome(s, j, w, a, kind, at, cancelRead) ==
    LET st == OutcomeState(kind, a, cancelRead /\ ~Has("OutcomeIgnoresCancel"))
        keep == Has("OutcomeKeepsOwner") /\ st = Succeeded
    IN /\ row' = [row EXCEPT ![j] = Record(s, [@ EXCEPT !.state = st,
                                                        !.owner = IF keep THEN @ ELSE NoOwner,
                                                        !.expiry = NoExpiry,
                                                        !.cancel = IF Has("SuccessKeepsCancel") /\ st # Cancelled
                                                                   THEN @ ELSE FALSE,
                                                        !.due = IF st = Scheduled THEN at ELSE @])]
       /\ liveLeases' = [liveLeases EXCEPT ![j] = EndLease(j)]
       /\ firstTerminal' = [firstTerminal EXCEPT ![j] = NoteTerminal(j, st)]
       /\ brokenRules' = brokenRules
             \cup Check(ContractFence(row[j], w, a, at), "OutcomeFenced")
             \cup Check(kind = "Failure" /\ row[j].cancel => st = Cancelled, "LeaseEndHonorsCancel")

DropRun(w, j, a) == unreported' = [unreported EXCEPT ![w] = @ \ {<<j, a>>}]

ReportUpdate(s) ==
    /\ sess[s].op = "Idle"
    /\ "Single" \in ReportPaths
    /\ LET w == WorkerOf(s) IN
       \E r \in unreported[w], kind \in Kinds, at \in CallTimes :
         LET j == r[1]
             a == r[2]
         IN /\ lockOf[j] = NoSession
            /\ DropRun(w, j, a)
            /\ IF Fence(row[j], w, a, at)
                 THEN ApplyOutcome(s, j, w, a, kind, at, row[j].cancel)
                 ELSE UNCHANGED <<row, liveLeases, firstTerminal, brokenRules>>
    /\ UNCHANGED <<now, lockOf, sess>>

\* BatchCancelBeforeLock only: the batch reads cancel_requested of row j
\* without a row lock, before ReportLock locks it.
ReportRead(s) ==
    /\ Has("BatchCancelBeforeLock")
    /\ sess[s].op = "Idle"
    /\ "Batch" \in ReportPaths
    /\ \E r \in unreported[WorkerOf(s)], kind \in Kinds, at \in CallTimes :
         sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = "ReportRead", !.at = at, !.job = r[1],
                                         !.att = r[2], !.kind = kind,
                                         !.cancelSeen = IF row[r[1]].cancel THEN {r[1]} ELSE {}]]
    /\ UNCHANGED <<now, row, lockOf, unreported, liveLeases, firstTerminal, brokenRules>>

ReportLockRow(s, j, a, kind, at, cancelSeen) ==
    LET w == WorkerOf(s)
        locks == CASE Adapter = "Oracle" -> row[j].state = Leased /\ Unlapsed(row[j], at)
                   [] Adapter = "Postgres" ->
                        /\ row[j].state = Leased
                        /\ row[j].owner = w
                        /\ (row[j].attempt = a \/ Has("OwnerOnlyFence"))
                   [] OTHER -> Fence(row[j], w, a, at)
    IN /\ lockOf[j] = NoSession
       /\ IF locks \/ Adapter = "Postgres"
            THEN /\ lockOf' = IF locks THEN [lockOf EXCEPT ![j] = s] ELSE lockOf
                 /\ sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = "Report", !.at = at,
                                !.held = IF locks THEN {j} ELSE {}, !.job = j, !.att = a,
                                !.kind = kind, !.cancelSeen = cancelSeen]]
                 /\ UNCHANGED unreported
            ELSE /\ DropRun(w, j, a)
                 /\ sess' = [sess EXCEPT ![s] = Idle]
                 /\ UNCHANGED lockOf

ReportLock(s) ==
    /\ "Batch" \in ReportPaths
    /\ \/ /\ sess[s].op = "Idle"
          /\ ~Has("BatchCancelBeforeLock")
          /\ \E r \in unreported[WorkerOf(s)], kind \in Kinds, at \in CallTimes :
               ReportLockRow(s, r[1], r[2], kind, at, {})
       \/ /\ sess[s].op = "ReportRead"
          /\ ReportLockRow(s, sess[s].job, sess[s].att, sess[s].kind, sess[s].at, sess[s].cancelSeen)
    /\ UNCHANGED <<now, row, liveLeases, firstTerminal, brokenRules>>

ReportCommit(s) ==
    /\ sess[s].op = "Report"
    /\ Free(sess[s].job, s)
    /\ LET me == sess[s]
           w == WorkerOf(s)
           j == me.job
           writes == IF Adapter = "SqlServer"
                     THEN TRUE
                     ELSE Fence(row[j], w, me.att, me.at)
           cancelRead == IF Has("BatchCancelBeforeLock") THEN j \in me.cancelSeen ELSE row[j].cancel
       IN /\ DropRun(w, j, me.att)
          /\ IF writes
               THEN ApplyOutcome(s, j, w, me.att, me.kind, me.at, cancelRead)
               ELSE UNCHANGED <<row, liveLeases, firstTerminal, brokenRules>>
    /\ Finish(s)
    /\ UNCHANGED now

-----------------------------------------------------------------------------
(* Postgres  PostgresJobStore.cs:1407-1409 (HeartbeatAsync, from 1398)
   SQL Server  SqlServerJobStore.cs:1299-1305 (HeartbeatAsync, from 1283)
     One UPDATE: SET lease_expiry = @expiry
       WHERE state = 2 AND lease_owner = @worker AND lease_expiry > @now
   Oracle  OracleJobStore.cs:1455-1458, 1474 (HeartbeatAsync, from 1430)
     SELECT ... WHERE job_id IN (...) AND state = 2 AND lease_owner = :worker
       AND lease_expiry > :now FOR UPDATE;  UPDATE ... SET lease_expiry *)

HeldJobs(w) == {r[1] : r \in unreported[w]}
Renews(r, w, at) == r.state = Leased /\ r.owner = w /\ Unlapsed(r, at)

HeartbeatUpdate(s) ==
    /\ sess[s].op = "Idle"
    /\ Adapter \in {"Postgres", "SqlServer"}
    /\ \E j \in HeldJobs(WorkerOf(s)), at \in CallTimes :
         /\ lockOf[j] = NoSession
         /\ Renews(row[j], WorkerOf(s), at)
         /\ row' = [row EXCEPT ![j].expiry = at + LeaseTicks]
    /\ UNCHANGED <<now, lockOf, sess, unreported, liveLeases, firstTerminal, brokenRules>>

HeartbeatLock(s) ==
    /\ sess[s].op = "Idle"
    /\ Adapter = "Oracle"
    /\ \E j \in HeldJobs(WorkerOf(s)), at \in CallTimes :
         /\ lockOf[j] = NoSession
         /\ Renews(row[j], WorkerOf(s), at)
         /\ lockOf' = [lockOf EXCEPT ![j] = s]
         /\ sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = "Heartbeat", !.at = at,
                                            !.held = {j}, !.job = j]]
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal, brokenRules>>

HeartbeatCommit(s) ==
    /\ sess[s].op = "Heartbeat"
    /\ row' = [row EXCEPT ![sess[s].job].expiry = sess[s].at + LeaseTicks]
    /\ Finish(s)
    /\ UNCHANGED <<now, unreported, liveLeases, firstTerminal, brokenRules>>

-----------------------------------------------------------------------------
(* A lease that ends without a success, by the expiry sweep or by
   RelinquishLeases. A job with a cancel requested ends Cancelled and the
   flag clears. Otherwise, below the ceiling the job goes back to Scheduled
   at @now (zero backoff); at the ceiling it dead-letters. The attempt and
   the cancel_requested that the locking read returns decide (LeaseEnd.Expire
   and LeaseEnd.Relinquish, RetryPolicy.cs:166-167).

   Postgres  PostgresJobStore.cs:1470-1475, 1537-1539, 1552-1555 (from 1452)
     SELECT job_id, attempt, cancel_requested ... WHERE state = 2
       AND lease_expiry <= @now ... FOR UPDATE SKIP LOCKED;
       UPDATE ... by id (retry, then Cancelled or dead-letter)
   SQL Server  SqlServerJobStore.cs:1368-1371, 1436, 1450-1451 (from 1348)
     SELECT TOP (@max) ... WITH (UPDLOCK, READPAST, ROWLOCK)
       WHERE state = 2 AND lease_expiry <= @now;  UPDATE j ... by id
   Oracle  OracleJobStore.cs:1528-1539, 1598-1607, 1619-1629 (from 1507)
     SELECT job_id, attempt, cancel_requested FROM jobs
       WHERE state = 2 AND lease_expiry <= :now AND job_id IN (
       SELECT ... WHERE state = 2 AND lease_expiry <= :now ... ROWNUM <= :max)
     ORDER BY lease_expiry FOR UPDATE SKIP LOCKED;  MERGE ... by id, no fence *)

ExpirePick(at) == {j \in Jobs : row[j].state = Leased /\ Lapsed(row[j], at)}

ExpireRecheck(s, j, at) ==
    IF Adapter = "Oracle"
    THEN SnapshotCurrent(s, j)
    ELSE row[j].state = Leased /\ Lapsed(row[j], at)

ExpireBegin(s) ==
    /\ sess[s].op = "Idle"
    /\ \E at \in CallTimes :
         /\ ExpirePick(at) # {}
         /\ Begin(s, "Expire", at, ExpirePick(at), "none")
    /\ UNCHANGED <<now, row, lockOf, unreported, liveLeases, firstTerminal, brokenRules>>

\* Visits row j: locks it when locks holds, and keeps the cancel_requested
\* value that the locking read returns when readsCancel holds.
LockReadingCancel(s, j, locks, readsCancel) ==
    /\ lockOf' = IF locks THEN [lockOf EXCEPT ![j] = s] ELSE lockOf
    /\ sess' = [sess EXCEPT ![s].todo = @ \ {j},
                            ![s].held = IF locks THEN @ \cup {j} ELSE @,
                            ![s].cancelSeen = IF locks /\ readsCancel /\ row[j].cancel THEN @ \cup {j} ELSE @]

\* LockRow in skip mode, reading cancel_requested.
ExpireLock(s) ==
    /\ sess[s].op = "Expire"
    /\ \E j \in sess[s].todo :
         LockReadingCancel(s, j, Free(j, s) /\ ExpireRecheck(s, j, sess[s].at), ~Has("ExpireIgnoresCancel"))
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal, brokenRules>>

\* A row read with the flag set ends Cancelled and clears it. A retry or a
\* dead-letter keeps the flag as it was: unset in the code, as after every
\* applied outcome, and set under the IgnoresCancel mutants, as the old
\* code left it.
LeaseEnded(s, j, at) ==
    LET st == IF j \in sess[s].cancelSeen THEN Cancelled
              ELSE IF row[j].attempt >= MaxAttempts THEN DeadLettered ELSE Scheduled
    IN Record(s, [row[j] EXCEPT !.state = st, !.owner = NoOwner, !.expiry = NoExpiry,
                                !.cancel = IF st = Cancelled THEN FALSE ELSE @,
                                !.due = IF st = Scheduled THEN at ELSE row[j].due])

HonorsCancel(s, H, at) == \A j \in H : row[j].cancel => LeaseEnded(s, j, at).state = Cancelled

ExpireCommit(s) ==
    /\ sess[s].op = "Expire"
    /\ sess[s].todo = {}
    /\ LET me == sess[s]
           H == me.held
       IN /\ row' = [j \in Jobs |-> IF j \in H THEN LeaseEnded(s, j, me.at) ELSE row[j]]
          /\ liveLeases' = [j \in Jobs |-> IF j \in H THEN EndLease(j) ELSE liveLeases[j]]
          /\ firstTerminal' = [j \in Jobs |->
                            IF j \in H THEN NoteTerminal(j, LeaseEnded(s, j, me.at).state) ELSE firstTerminal[j]]
          /\ brokenRules' = brokenRules
                \cup Check(\A j \in H : row[j].state = Leased /\ Lapsed(row[j], me.at), "ExpireOnce")
                \cup Check(HonorsCancel(s, H, me.at), "LeaseEndHonorsCancel")
    /\ Finish(s)
    /\ UNCHANGED <<now, unreported>>

-----------------------------------------------------------------------------
(* Postgres  PostgresJobStore.cs:1630-1633, 1698-1701, 1721-1725 (from 1616)
     SELECT job_id, attempt, queue, cancel_requested ... WHERE state = 2
       AND lease_owner = @owner ... FOR UPDATE
   SQL Server  SqlServerJobStore.cs:1535-1538, 1595-1599, 1611-1616 (from 1518)
     SELECT job_id, attempt, cancel_requested ... WITH (UPDLOCK, ROWLOCK, FORCESEEK)
       WHERE state = 2 AND lease_owner = @owner
   Oracle  OracleJobStore.cs:1711-1714, 1776-1783, 1796-1805 (from 1697)
     SELECT job_id, attempt, cancel_requested ... WHERE state = 2
       AND lease_owner = :owner ORDER BY job_id FOR UPDATE
   Each then writes the locked rows by id: Cancelled with the flag cleared
   for a row read with it set, else Scheduled, or DeadLettered at the
   ceiling. The lock waits. *)

RelinquishHolds(j, w) ==
    IF Has("RelinquishNoLeasedCheck")
    THEN row[j].owner = w
    ELSE row[j].state = Leased /\ row[j].owner = w

RelinquishPick(w) == {j \in Jobs : RelinquishHolds(j, w)}

RelinquishBegin(s) ==
    /\ sess[s].op = "Idle"
    /\ \E at \in CallTimes :
         /\ RelinquishPick(WorkerOf(s)) # {}
         /\ sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = "Relinquish", !.at = at,
                                            !.todo = RelinquishPick(WorkerOf(s))]]
    /\ UNCHANGED <<now, row, lockOf, unreported, liveLeases, firstTerminal, brokenRules>>

\* LockRow in wait mode, reading cancel_requested.
RelinquishLock(s) ==
    /\ sess[s].op = "Relinquish"
    /\ \E j \in sess[s].todo :
         /\ Free(j, s)
         /\ LockReadingCancel(s, j, RelinquishHolds(j, WorkerOf(s)), ~Has("RelinquishIgnoresCancel"))
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal, brokenRules>>

RelinquishCommit(s) ==
    /\ sess[s].op = "Relinquish"
    /\ sess[s].todo = {}
    /\ LET me == sess[s]
           w == WorkerOf(s)
           H == me.held
       IN /\ row' = [j \in Jobs |-> IF j \in H THEN LeaseEnded(s, j, me.at) ELSE row[j]]
          /\ liveLeases' = [j \in Jobs |-> IF j \in H THEN EndLease(j) ELSE liveLeases[j]]
          /\ firstTerminal' = [j \in Jobs |->
                            IF j \in H THEN NoteTerminal(j, LeaseEnded(s, j, me.at).state) ELSE firstTerminal[j]]
          /\ brokenRules' = brokenRules
                \cup Check(\A j \in H : row[j].state = Leased /\ row[j].owner = w, "RelinquishOnlyHeld")
                \cup Check(HonorsCancel(s, H, me.at), "LeaseEndHonorsCancel")
    /\ Finish(s)
    /\ UNCHANGED <<now, unreported>>

-----------------------------------------------------------------------------
(* The lock and the guard are one step; the commit can come later, because
   a caller transaction holds the row lock until it commits.

   Postgres  PostgresJobStore.cs:1912-1919 (RescheduleCoreAsync, from 1897)
     WITH old AS (SELECT ... WHERE job_id = @id AND state IN (0, 1) FOR UPDATE)
     UPDATE ... SET due_time = @due FROM old
   SQL Server  SqlServerJobStore.cs:1804-1806 (RescheduleCoreAsync, from 1794)
     UPDATE ... SET due_time = @due WHERE job_id = @id AND state IN (0, 1)
   Oracle  OracleJobStore.cs:1999-2004 (RescheduleCoreAsync, from 1983)
     SELECT due_time ... WHERE job_id = :id AND state IN (0, 1) FOR UPDATE;
     UPDATE ... SET due_time = :due WHERE job_id = :id *)

RescheduleLock(s) ==
    /\ sess[s].op = "Idle"
    /\ \E j \in Jobs, at \in CallTimes :
         /\ lockOf[j] = NoSession
         /\ row[j].state = Scheduled
         /\ lockOf' = [lockOf EXCEPT ![j] = s]
         /\ sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = "Reschedule", !.at = at,
                                            !.held = {j}, !.job = j]]
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal, brokenRules>>

RescheduleCommit(s) ==
    /\ sess[s].op = "Reschedule"
    /\ row' = [row EXCEPT ![sess[s].job].due = sess[s].at + 1]
    /\ Finish(s)
    /\ UNCHANGED <<now, unreported, liveLeases, firstTerminal, brokenRules>>

-----------------------------------------------------------------------------
(* CancelJobAsync on a Leased job, the branch that sets the flag. The lock
   waits and reads the latest row. A job that is not Leased takes the
   other branches, which the model leaves out.

   Postgres  PostgresJobStore.cs:1780, 1815 (CancelJobAsync, from 1770)
     SELECT state, attempt ... WHERE job_id = @id FOR UPDATE;
     UPDATE ... SET cancel_requested = true WHERE job_id = @id
   SQL Server  SqlServerJobStore.cs:1675, 1710 (CancelJobAsync, from 1664)
     SELECT state, attempt ... WITH (UPDLOCK, ROWLOCK) WHERE job_id = @id;
     UPDATE ... SET cancel_requested = 1 WHERE job_id = @id
   Oracle  OracleJobStore.cs:1868, 1903 (CancelJobAsync, from 1858)
     SELECT state, attempt ... WHERE job_id = :id FOR UPDATE;
     UPDATE ... SET cancel_requested = 1 WHERE job_id = :id

   The mutant CancelNoLock reads and writes the row without the row lock, so
   the flag can commit while a sweep, a relinquish, or an outcome holds the
   row and has already read it unset. *)

CancelLock(s) ==
    /\ CancelRequests
    /\ sess[s].op = "Idle"
    /\ \E j \in Jobs :
         /\ (lockOf[j] = NoSession \/ Has("CancelNoLock"))
         /\ row[j].state = Leased
         /\ ~row[j].cancel
         /\ lockOf' = IF Has("CancelNoLock") THEN lockOf ELSE [lockOf EXCEPT ![j] = s]
         /\ sess' = [sess EXCEPT ![s] = [Idle EXCEPT !.op = "Cancel",
                                         !.held = IF Has("CancelNoLock") THEN {} ELSE {j}, !.job = j]]
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal, brokenRules>>

CancelCommit(s) ==
    /\ sess[s].op = "Cancel"
    /\ row' = [row EXCEPT ![sess[s].job].cancel = TRUE]
    /\ Finish(s)
    /\ UNCHANGED <<now, unreported, liveLeases, firstTerminal, brokenRules>>

-----------------------------------------------------------------------------

Rollback(s) ==
    /\ sess[s].op # "Idle"
    /\ Finish(s)
    /\ UNCHANGED <<now, row, unreported, liveLeases, firstTerminal, brokenRules>>

Tick ==
    /\ now < MaxTime
    /\ now' = now + 1
    /\ UNCHANGED <<row, lockOf, sess, unreported, liveLeases, firstTerminal, brokenRules>>

\* Without this step, TLC reports a state where nothing is left to do as a
\* deadlock.
Done ==
    /\ now = MaxTime
    /\ \A s \in Sessions : sess[s].op = "Idle"
    /\ UNCHANGED vars

Init ==
    /\ now = 0
    /\ row = [j \in Jobs |-> [state |-> Scheduled, attempt |-> 0, owner |-> NoOwner,
                              expiry |-> NoExpiry, due |-> 0, log |-> <<0>>, counter |-> 0,
                              cancel |-> FALSE]]
    /\ lockOf = [j \in Jobs |-> NoSession]
    /\ sess = [s \in Sessions |-> Idle]
    /\ unreported = [w \in Workers |-> {}]
    /\ liveLeases = [j \in Jobs |-> {}]
    /\ firstTerminal = [j \in Jobs |-> NotTerminal]
    /\ brokenRules = {}

Next ==
    \/ Tick
    \/ Done
    \/ \E s \in Sessions :
         \/ ClaimBegin(s) \/ ClaimLock(s) \/ ClaimCommit(s)
         \/ ReportUpdate(s) \/ ReportRead(s) \/ ReportLock(s) \/ ReportCommit(s)
         \/ HeartbeatUpdate(s) \/ HeartbeatLock(s) \/ HeartbeatCommit(s)
         \/ ExpireBegin(s) \/ ExpireLock(s) \/ ExpireCommit(s)
         \/ RelinquishBegin(s) \/ RelinquishLock(s) \/ RelinquishCommit(s)
         \/ RescheduleLock(s) \/ RescheduleCommit(s)
         \/ CancelLock(s) \/ CancelCommit(s)
         \/ Rollback(s)

Spec == Init /\ [][Next]_vars

JobSymmetry == Permutations(Jobs)

-----------------------------------------------------------------------------

TypeOK ==
    /\ now \in 0..MaxTime
    /\ \A j \in Jobs :
         /\ row[j].state \in {Scheduled, Leased, Succeeded, Cancelled, DeadLettered}
         /\ row[j].owner \in Workers \cup {NoOwner}
         /\ row[j].cancel \in BOOLEAN
         /\ lockOf[j] \in Sessions \cup {NoSession}
    /\ \A s \in Sessions :
         sess[s].op \in {"Idle", "Claim", "ReportRead", "Report", "Heartbeat", "Expire", "Relinquish",
                         "Reschedule", "Cancel"}

SingleLease == \A j \in Jobs : Cardinality(liveLeases[j]) <= 1

OutcomeFenced == "OutcomeFenced" \notin brokenRules

ClaimOnlyDue == "ClaimOnlyDue" \notin brokenRules

ExpireOnce == "ExpireOnce" \notin brokenRules

LeaseEndHonorsCancel == "LeaseEndHonorsCancel" \notin brokenRules

RelinquishOnlyHeld == "RelinquishOnlyHeld" \notin brokenRules

TerminalStays == \A j \in Jobs : firstTerminal[j] # NotTerminal => row[j].state = firstTerminal[j]

NoHalt == "NoHalt" \notin brokenRules

LogOrdered == \A j \in Jobs : \A i \in 1..(Len(row[j].log) - 1) : row[j].log[i] < row[j].log[i + 1]

LogCapped == \A j \in Jobs : Len(row[j].log) <= TransitionCap

NoOrdinalCollision == "OrdinalCollision" \notin brokenRules

CancelOnlyWhileLeased == \A j \in Jobs : row[j].cancel => row[j].state = Leased

OwnerOnlyWhileLeased ==
    \A j \in Jobs : (row[j].owner # NoOwner \/ row[j].expiry # NoExpiry) <=> row[j].state = Leased

=============================================================================
