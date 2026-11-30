using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Diagnostics;
using System.Threading;
using NUnit.Framework;

namespace VisualPinball.Engine.PinMAME.Test
{
	public class PinMameRealtimeOutputsTests
	{
		private FakeReader _reader;
		private RecordingSink _sink;
		private PinMameRealtimeOutputs _outputs;
		private long _now;

		[SetUp]
		public void SetUp()
		{
			_reader = new FakeReader();
			_sink = new RecordingSink();
			_outputs = new PinMameRealtimeOutputs(_reader);
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
		}

		[Test]
		public void UnmappedOutputsReachTheFeed()
		{
			Subscribe();
			_outputs.Solenoid(40, 1);
			_reader.Lamps.Enqueue((77, 1));
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Solenoid, 40, 1), (PinMameOutputKind.Lamp, 77, 1) }));
		}

		[Test]
		public void SwitchesPinMameChangesItselfAreReadOnEveryPoll()
		{
			_outputs.Prepare(new[] { 33, 15 }, Array.Empty<int>());
			Subscribe();
			// a mech switch: PinMAME closes and opens it, the engine never applies it
			_reader.SetSwitch(33, true);
			_outputs.Poll(true);
			_reader.SetSwitch(33, false);
			_outputs.Poll(true);
			// an applied switch arrives through the ring, so its read back does not repeat it
			_outputs.Switch(15, true);
			_reader.SetSwitch(15, true);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Switch, 33, 1), (PinMameOutputKind.Switch, 33, 0), (PinMameOutputKind.Switch, 15, 1) }));
		}

		[Test]
		public void TheRestOfTheMatrixIsReadAColumnPerPoll()
		{
			// a Whitestar game whose built-in mech drives switches the table doesn't map, and a cabinet switch
			UseClock();
			_outputs.BeginSession(PinMameSwitchNumbering.Sequential);
			_outputs.Prepare(new[] { 17 }, Array.Empty<int>());
			Subscribe();
			_reader.SetSwitch(45, true);
			_reader.SetSwitch(-3, true);
			for (var i = 0; i < PinMameSwitchMatrix.Columns; i++) {
				_outputs.Poll(true);
			}
			Assert.That(_sink.Changes, Is.EquivalentTo(new[] { (PinMameOutputKind.Switch, 45, 1), (PinMameOutputKind.Switch, -3, 1) }));

			// a poll on time reads the mapped switches and 8 of the matrix, not all of it
			for (var i = 0; i < 20; i++) {
				_reader.SwitchReads = 0;
				_outputs.Poll(true);
				Assert.That(_reader.SwitchReads, Is.EqualTo(1 + PinMameSwitchMatrix.Rows));
			}
		}

		[Test]
		public void APollThatComesLateReadsTheWholeMatrix()
		{
			UseClock();
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			Subscribe();
			_outputs.Poll(true);
			_reader.SwitchReads = 0;
			// the frame update polls when no simulation thread does
			_reader.SetSwitch(45, true);
			_reader.SetSwitch(158, true);
			_now += Stopwatch.Frequency / 200;
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EquivalentTo(new[] { (PinMameOutputKind.Switch, 45, 1), (PinMameOutputKind.Switch, 158, 1) }));
		}

		[Test]
		public void OnlySwitchesInsideTheMatrixAreRead()
		{
			// row 9, row 0, nothing, negative, row 9 of column 15, column 16, far out
			var outside = _outputs.Prepare(new[] { 9, 10, 0, -1, 159, 161, 2047, 33 }, Array.Empty<int>());
			Assert.That(outside, Is.EqualTo(7));
			_reader.Validate = PinMameSwitchNumbering.Wpc;
			Subscribe();
			for (var i = 0; i < 40; i++) {
				_sink.Requested = i % 10 == 0;
				_outputs.Poll(true);
			}
			Assert.That(_reader.Invalid, Is.Empty);
			Assert.That(_reader.SwitchReads, Is.GreaterThan(PinMameSwitchMatrix.Size));
		}

		[Test]
		public void WithAnUnknownNumberingNoSwitchIsReadButAppliedOnesAreReported()
		{
			_outputs.BeginSession(PinMameSwitchNumbering.Unknown);
			Assert.That(_outputs.Prepare(new[] { 5, 77 }, Array.Empty<int>()), Is.EqualTo(0));
			_outputs.SetSink(_sink);
			_outputs.Switch(77, true);
			_sink.Requested = true;
			_reader.SwitchReads = 0;
			_outputs.Poll(true);
			_outputs.Poll(true);
			Assert.That(_reader.SwitchReads, Is.EqualTo(0));
			Assert.That(_sink.Snapshot.Where(e => e.Item1 == PinMameOutputKind.Switch), Is.EqualTo(new[] { (PinMameOutputKind.Switch, 5, 0), (PinMameOutputKind.Switch, 77, 1) }));
		}

		[Test]
		public void AppliedSwitchesAreKeptBeforeAnybodySubscribes()
		{
			// a system whose switches can't be read back: the trough switch closed at start-up, another closed and opened later
			_outputs.BeginSession(PinMameSwitchNumbering.Unknown);
			_outputs.Switch(77, true);
			_outputs.Prepare(new[] { 5, 77, 12 }, Array.Empty<int>());
			_outputs.Switch(12, true);
			_outputs.Switch(12, false);
			_outputs.Switch(5, true);
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Snapshot.Where(e => e.Item1 == PinMameOutputKind.Switch), Is.EqualTo(new[] { (PinMameOutputKind.Switch, 5, 1), (PinMameOutputKind.Switch, 12, 0), (PinMameOutputKind.Switch, 77, 1) }));
		}

		[Test]
		public void SwitchesAreNotReadWhileTheRomIsStopped()
		{
			_outputs.Prepare(new[] { 33 }, Array.Empty<int>());
			Subscribe();
			_reader.SwitchReads = 0;
			_reader.SetSwitch(33, true);
			_outputs.Poll(false);
			Assert.That(_reader.SwitchReads, Is.EqualTo(0));
			Assert.That(_sink.Changes, Is.Empty);
		}

		[Test]
		public void AReadBetweenPinMameClearingAndSettingASwitchIsNotPublished()
		{
			_outputs.Prepare(new[] { 33 }, Array.Empty<int>());
			Subscribe();
			_reader.SetSwitch(33, true);
			_outputs.Poll(true);
			// core_setSw clears the bit and sets it again; one read sees it open
			_reader.GlitchOnce(33);
			_outputs.Poll(true);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Switch, 33, 1) }));
		}

		[Test]
		public void TheSnapshotCoversEveryElementThenTheBoundaryThenOnlyChanges()
		{
			_outputs.Prepare(new[] { 21, 33 }, new[] { 95 });
			_outputs.MarkUserMechRegistered(1);
			_outputs.SetSink(_sink);
			_outputs.Solenoid(28, 1);
			_reader.Lamps.Enqueue((45, 1));
			_reader.Lamps.Enqueue((101, 1));
			_reader.GIs.Enqueue((2, 8));
			_reader.SetSwitch(33, true);
			_reader.SetSwitch(-3, true);
			_sink.Requested = true;
			_outputs.Poll(true);

			var snapshot = _sink.Snapshot;
			Assert.That(snapshot.Where(e => e.Item1 == PinMameOutputKind.Solenoid).Select(e => e.Item2), Is.EqualTo(Enumerable.Range(1, 72)));
			Assert.That(snapshot, Does.Contain((PinMameOutputKind.Solenoid, 28, 1)));
			Assert.That(snapshot.Where(e => e.Item1 == PinMameOutputKind.GeneralIllumination), Is.EqualTo(Enumerable.Range(0, 8).Select(n => (PinMameOutputKind.GeneralIllumination, n, n == 2 ? 8 : 0))));
			// the standard lamps, the ones the table maps and the ones PinMAME reported, off ones included
			var lamps = Enumerable.Range(0, 64).Select(i => PinMameSwitchMatrix.LampNumber(PinMameSwitchNumbering.Wpc, i)).Concat(new[] { 95, 101 }).OrderBy(n => n);
			Assert.That(snapshot.Where(e => e.Item1 == PinMameOutputKind.Lamp), Is.EqualTo(lamps.Select(n => (PinMameOutputKind.Lamp, n, n == 45 || n == 101 ? 1 : 0))));
			// the whole matrix, as read
			var switches = snapshot.Where(e => e.Item1 == PinMameOutputKind.Switch).ToArray();
			Assert.That(switches.Select(e => e.Item2), Is.EqualTo(Enumerable.Range(0, PinMameSwitchMatrix.Size).Select(i => PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Wpc, i)).OrderBy(n => n)));
			Assert.That(switches.Where(e => e.Item3 == 1).Select(e => e.Item2), Is.EqualTo(new[] { 33 }), "-3 isn't a WPC switch");
			Assert.That(snapshot.Where(e => e.Item1 == PinMameOutputKind.Mech), Is.EqualTo(new[] { (PinMameOutputKind.Mech, 1, 0), (PinMameOutputKind.Mech, -1, 0) }));
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
			_sink.Changes.Clear();

			_outputs.Solenoid(28, 1);
			_outputs.Solenoid(28, 0);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Solenoid, 28, 0) }));
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
		}

		[Test]
		public void AReceiverBoundBeforeTheRomStartsWaitsUntilTheGameIsPrepared()
		{
			_outputs = new PinMameRealtimeOutputs(_reader);
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_outputs.Poll(false);
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(0), "no game yet");

			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Solenoid(12, 1);
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(0), "the ROM runs, but its outputs aren't known yet");
			Assert.That(_sink.BeginCalls, Is.EqualTo(0));

			_reader.SetSwitch(33, true);
			_outputs.Prepare(new[] { 33 }, new[] { 95 });
			_outputs.Poll(false);
			Assert.That(_sink.Boundaries, Is.EqualTo(0), "stopped again");
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Solenoid, 12, 1)));
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Switch, 33, 1)));
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Lamp, 95, 0)));
			Assert.That(_sink.Snapshot.Count(e => e.Item1 == PinMameOutputKind.Switch), Is.EqualTo(PinMameSwitchMatrix.Size));
		}

		[Test]
		public void ASnapshotThatFailsIsAbortedAndSentAgain()
		{
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_sink.ThrowOnSnapshotValue = 10;
			Assert.Throws<InvalidOperationException>(() => _outputs.Poll(true));
			Assert.That(_sink.Aborts, Is.EqualTo(1));
			Assert.That(_sink.Boundaries, Is.EqualTo(0));

			_sink.Snapshot.Clear();
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
			Assert.That(_sink.Snapshot.Count(e => e.Item1 == PinMameOutputKind.Solenoid), Is.EqualTo(72));
		}

		[Test]
		public void ASnapshotThatTheEndOfItsGameInterruptsIsAborted()
		{
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_sink.OnSnapshotValue = () => {
				_sink.OnSnapshotValue = null;
				_outputs.EndSession();
			};
			_outputs.Poll(true);
			Assert.That(_sink.Aborts, Is.EqualTo(1));
			Assert.That(_sink.Boundaries, Is.EqualTo(0));

			// the next game's snapshot
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
		}

		[Test]
		public void AReceiverThatJoinsLaterGetsTheStateTheOthersSaw()
		{
			Subscribe();
			_outputs.Solenoid(9, 255);
			_reader.Lamps.Enqueue((61, 1));
			_outputs.Poll(true);
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Solenoid, 9, 255)));
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Lamp, 61, 1)));
		}

		[Test]
		public void MechPositionAndSpeedAreSeparateElements()
		{
			Subscribe();
			_outputs.Mech(1, 100, 5);
			_outputs.Mech(1, 120, 5);
			_outputs.Mech(1, 120, 0);
			// not a user mech
			_outputs.Mech(6, 50, 1);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] {
				(PinMameOutputKind.Mech, 1, 100), (PinMameOutputKind.Mech, -1, 5), (PinMameOutputKind.Mech, 1, 120), (PinMameOutputKind.Mech, -1, 0),
			}));
		}

		[Test]
		public void AFirstReceiverGetsTheLatestMechStateButNotTheLastGames()
		{
			// nobody listens while the mech moves
			_outputs.Mech(1, 100, 5);
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Snapshot.Where(e => e.Item1 == PinMameOutputKind.Mech), Is.EqualTo(new[] { (PinMameOutputKind.Mech, 1, 100), (PinMameOutputKind.Mech, -1, 5) }));

			_outputs.SetSink(null);
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_sink.Snapshot.Clear();
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Snapshot.Where(e => e.Item1 == PinMameOutputKind.Mech), Is.Empty);
		}

		[Test]
		public void ModulatedValuesKeepTheirOrderAcrossSolenoidsAndMechs()
		{
			Subscribe();
			_outputs.Solenoid(9, 255);
			_outputs.Mech(2, 10, 1);
			_outputs.Solenoid(9, 128);
			_outputs.Solenoid(9, 128);
			_outputs.Solenoid(9, 0);
			_outputs.Solenoid(9, 255);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] {
				(PinMameOutputKind.Solenoid, 9, 255), (PinMameOutputKind.Mech, 2, 10), (PinMameOutputKind.Mech, -2, 1),
				(PinMameOutputKind.Solenoid, 9, 128), (PinMameOutputKind.Solenoid, 9, 0), (PinMameOutputKind.Solenoid, 9, 255),
			}));
		}

		[Test]
		public void ConcurrentProducersKeepTheirOrderAndLoseNothing()
		{
			Subscribe();
			const int producers = 4, values = 1500;
			var done = 0;
			var poller = new Thread(() => {
				while (Volatile.Read(ref done) == 0) {
					_outputs.Poll(false);
				}
			});
			poller.Start();
			var threads = Enumerable.Range(0, producers).Select(p => new Thread(() => {
				for (var i = 0; i < values; i++) {
					// unknown to the matrix, so only the ring reports them
					_outputs.Switch(1000 + p, (i & 1) == 0);
				}
			})).ToArray();
			foreach (var thread in threads) thread.Start();
			foreach (var thread in threads) thread.Join();
			Volatile.Write(ref done, 1);
			poller.Join();
			_outputs.Poll(false);

			Assert.That(_sink.Changes.Any(e => e.Item1 == PinMameOutputKind.Overflow), Is.False);
			for (var p = 0; p < producers; p++) {
				var number = 1000 + p;
				Assert.That(_sink.Changes.Where(e => e.Item2 == number).Select(e => e.Item3), Is.EqualTo(Enumerable.Range(0, values).Select(i => (i & 1) == 0 ? 1 : 0)), $"producer {p}");
			}
		}

		[Test]
		public void GiIsNotReplayedAcrossPolls()
		{
			Subscribe();
			_reader.GIs.Enqueue((2, 8));
			_outputs.Poll(true);
			_outputs.Poll(true);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_outputs.ReadOnMainThread(lamps, gis);
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.GeneralIllumination, 2, 8) }));
			Assert.That(gis, Is.Empty);
			Assert.That(_reader.LampReads, Is.EqualTo(3), "the poll owns the reads");
		}

		[Test]
		public void TheMainThreadDispatchesWhatWasReadWithOrWithoutTheFeed()
		{
			// without a sink the main thread reads, and dispatches every change in PinMAME's order
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_reader.Lamps.Enqueue((13, 1));
			_reader.Lamps.Enqueue((11, 1));
			_reader.GIs.Enqueue((0, 8));
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(Pairs(lamps), Is.EqualTo(new[] { (13, 1), (11, 1) }));
			Assert.That(Pairs(gis), Is.EqualTo(new[] { (0, 8) }));

			// with one, the poll reads; the main thread gets the same changes, one per lamp per frame
			Subscribe();
			_reader.Lamps.Enqueue((11, 0));
			_reader.Lamps.Enqueue((12, 1));
			_reader.Lamps.Enqueue((13, 0));
			_outputs.Poll(true);
			_reader.Lamps.Enqueue((12, 0));
			_reader.Lamps.Enqueue((14, 1));
			_reader.Lamps.Enqueue((11, 1));
			_reader.GIs.Enqueue((0, 4));
			_outputs.Poll(true);
			_reader.Lamps.Enqueue((12, 1));
			_outputs.Poll(true);
			var reads = _reader.LampReads;
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(_reader.LampReads, Is.EqualTo(reads));
			Assert.That(Pairs(lamps), Is.EqualTo(new[] { (12, 1), (13, 0), (14, 1) }), "11 is back on, as dispatched before");
			Assert.That(Pairs(gis), Is.EqualTo(new[] { (0, 4) }));
			Assert.That(_sink.Changes.Where(e => e.Item1 == PinMameOutputKind.Lamp && e.Item2 == 12).Select(e => e.Item3), Is.EqualTo(new[] { 1, 0, 1 }));
		}

		[Test]
		public void WhatTheMainThreadReadsWhileThePollStallsReachesTheFeedInOrder()
		{
			Subscribe();
			_outputs.Poll(true);
			Thread.Sleep(300);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			// a flash across two frames
			_reader.Lamps.Enqueue((11, 1));
			_reader.GIs.Enqueue((3, 8));
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(Pairs(lamps), Is.EqualTo(new[] { (11, 1) }));
			_reader.Lamps.Enqueue((11, 0));
			_reader.GIs.Enqueue((3, 0));
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(Pairs(lamps), Is.EqualTo(new[] { (11, 0) }));

			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] {
				(PinMameOutputKind.Lamp, 11, 1), (PinMameOutputKind.GeneralIllumination, 3, 8), (PinMameOutputKind.Lamp, 11, 0), (PinMameOutputKind.GeneralIllumination, 3, 0),
			}));
		}

		[Test]
		public void LampsReadWhileThePollStallsKeepTheirOrderWithTheCoils()
		{
			Subscribe();
			_outputs.Poll(true);
			Thread.Sleep(300);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_reader.Lamps.Enqueue((11, 1));
			_outputs.ReadOnMainThread(lamps, gis);
			_outputs.Solenoid(28, 1);
			_reader.Lamps.Enqueue((11, 0));
			_outputs.ReadOnMainThread(lamps, gis);
			_outputs.Solenoid(28, 0);

			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] {
				(PinMameOutputKind.Lamp, 11, 1), (PinMameOutputKind.Solenoid, 28, 1), (PinMameOutputKind.Lamp, 11, 0), (PinMameOutputKind.Solenoid, 28, 0),
			}));
		}

		[Test]
		public void LampReadsWaitBehindAnEntryAProducerIsStillWriting()
		{
			Subscribe();
			var stalled = ReserveSlot();
			_reader.Lamps.Enqueue((11, 1));
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.Empty, "the lamp came after the stalled coil");

			FinishSlot(stalled, PinMameOutputKind.Solenoid, 28, 1);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Solenoid, 28, 1), (PinMameOutputKind.Lamp, 11, 1) }));
		}

		[Test]
		public void ASwitchPulseQueuedBehindAnEntryStillBeingWrittenIsNotHiddenByTheRead()
		{
			_outputs.Prepare(new[] { 15 }, Array.Empty<int>());
			Subscribe();
			var stalled = ReserveSlot();
			_reader.SetSwitch(15, true);
			_outputs.Switch(15, true);
			_reader.SetSwitch(15, false);
			_outputs.Switch(15, false);
			_reader.SetSwitch(15, true);
			_outputs.Switch(15, true);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.Empty, "the read waits for the ring");

			FinishSlot(stalled, PinMameOutputKind.Solenoid, 28, 1);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] {
				(PinMameOutputKind.Solenoid, 28, 1), (PinMameOutputKind.Switch, 15, 1), (PinMameOutputKind.Switch, 15, 0), (PinMameOutputKind.Switch, 15, 1),
			}));
		}

		[Test]
		public void AnEntryStillBeingWrittenWhenTheRingOverflowedIsNotPublishedAfterTheResync()
		{
			Subscribe();
			// a producer stalls writing "coil on", the coil goes off, and the ring fills up behind it
			var stalled = ReserveSlot();
			_outputs.Solenoid(28, 0);
			_outputs.Solenoid(28, 1);
			_outputs.Solenoid(28, 0);
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize; i++) {
				_outputs.Solenoid(40, i & 1);
			}
			_outputs.Poll(true);
			Assert.That(_sink.Changes.Single(e => e.Item1 == PinMameOutputKind.Overflow).Item2, Is.EqualTo(PinMameRealtimeOutputs.OverflowOutputs));
			_sink.Changes.Clear();

			FinishSlot(stalled, PinMameOutputKind.Solenoid, 28, 1);
			_outputs.Poll(true);
			_outputs.Poll(true);
			Assert.That(_sink.Changes.Where(e => e.Item2 == 28), Is.Empty, "the old coil-on stays history");
		}

		[Test]
		public void AStallTooLongForTheBacklogIsReportedAsAnOverflow()
		{
			Subscribe();
			_outputs.Poll(true);
			Thread.Sleep(300);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			for (var round = 0; round < 10; round++) {
				for (var number = 0; number < 2000; number++) _reader.Lamps.Enqueue((number, (round + number) & 1));
				_outputs.ReadOnMainThread(lamps, gis);
			}
			_outputs.Poll(true);

			var overflow = _sink.Changes.FindIndex(e => e.Item1 == PinMameOutputKind.Overflow);
			Assert.That(overflow, Is.EqualTo(PinMameRealtimeOutputs.FeedBacklogSize - 1000), "everything up to the loss in order (the first round's even lamps were off already), then the loss");
			Assert.That(_sink.Changes[overflow], Is.EqualTo((PinMameOutputKind.Overflow, PinMameRealtimeOutputs.OverflowLamps, 20000 - PinMameRealtimeOutputs.FeedBacklogSize)));
			var last = new Dictionary<int, int>();
			foreach (var (kind, number, value) in _sink.Changes) {
				if (kind == PinMameOutputKind.Lamp) last[number] = value;
			}
			for (var number = 0; number < 2000; number++) {
				Assert.That(last.TryGetValue(number, out var value) ? value : 0, Is.EqualTo((9 + number) & 1), $"lamp {number}");
			}
		}

		[Test]
		public void AnEndedSessionTurnsTheFeedOffAndTheMainThreadForgetsSilently()
		{
			Subscribe();
			_outputs.Solenoid(28, 1);
			_reader.Lamps.Enqueue((11, 1));
			_reader.GIs.Enqueue((1, 8));
			_outputs.Poll(true);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_outputs.ReadOnMainThread(lamps, gis);
			_sink.Changes.Clear();

			_outputs.EndSession();
			_outputs.Poll(false);
			Assert.That(_sink.Changes, Is.EquivalentTo(new[] { (PinMameOutputKind.Solenoid, 28, 0), (PinMameOutputKind.Lamp, 11, 0), (PinMameOutputKind.GeneralIllumination, 1, 0) }));
			Assert.That(_outputs.IsReady, Is.False);

			// the next game turns lamp 11 on again, which the main thread dispatches
			_outputs.BeginRun();
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_reader.Lamps.Enqueue((11, 1));
			_outputs.Poll(true);
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(Pairs(lamps), Is.EqualTo(new[] { (11, 1) }));
			Assert.That(gis, Is.Empty);
		}

		[Test]
		public void ASoftResetStartsFromWhatPinMameReportedBefore()
		{
			Subscribe();
			_reader.Lamps.Enqueue((11, 1));
			_reader.GIs.Enqueue((1, 8));
			_outputs.Poll(true);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_outputs.ReadOnMainThread(lamps, gis);

			// PinMAME resets without a new run: it keeps what it reported, so it won't report lamp 11 and GI 1 again
			_outputs.EndSession();
			_outputs.Poll(false);
			_outputs.ReadOnMainThread(lamps, gis);
			_sink.Changes.Clear();
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EquivalentTo(new[] { (PinMameOutputKind.Lamp, 11, 1), (PinMameOutputKind.GeneralIllumination, 1, 8) }));
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(Pairs(lamps), Is.EqualTo(new[] { (11, 1) }));
			Assert.That(Pairs(gis), Is.EqualTo(new[] { (1, 8) }));
		}

		[Test]
		public void AnEndedSessionDropsWhatItQueuedAndItsMechs()
		{
			_outputs.MarkUserMechRegistered(2);
			Subscribe();
			_outputs.Mech(1, 100, 5);
			_outputs.Poll(true);
			// queued, but the game ends before the poll
			_outputs.Solenoid(28, 1);
			_outputs.Mech(1, 110, 5);
			_outputs.EndSession();
			_sink.Changes.Clear();
			_outputs.Poll(false);
			Assert.That(_sink.Changes.Where(e => e.Item1 != PinMameOutputKind.Lamp), Is.Empty, "no old pulse, no old mech");

			// a restart while values were queued, without the end in between
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Solenoid(28, 1);
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_sink.Changes.Clear();
			_sink.Snapshot.Clear();
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Changes.Where(e => e.Item1 == PinMameOutputKind.Solenoid), Is.Empty);
			Assert.That(_sink.Snapshot.Where(e => e.Item1 == PinMameOutputKind.Mech), Is.Empty, "the last game's mechs");
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Solenoid, 28, 0)));
		}

		[Test]
		public void ARestartReplaysTheNewGamesValuesFromItsStart()
		{
			Subscribe();
			_outputs.Solenoid(9, 128);
			_outputs.Poll(true);
			_sink.Changes.Clear();

			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Solenoid(9, 64);
			_outputs.Solenoid(9, 128);
			_outputs.Poll(true);
			Assert.That(_sink.Changes.Where(e => e.Item1 == PinMameOutputKind.Solenoid), Is.EqualTo(new[] {
				(PinMameOutputKind.Solenoid, 9, 0), (PinMameOutputKind.Solenoid, 9, 64), (PinMameOutputKind.Solenoid, 9, 128),
			}));
		}

		[Test]
		public void ASnapshotIsNotTakenWhenTheGameRestartsDuringThePoll()
		{
			Subscribe();
			_outputs.Solenoid(9, 255);
			_sink.Requested = true;
			// the ROM restarts and is prepared while the poll publishes the old game's coil
			_sink.OnChange = () => {
				_sink.OnChange = null;
				_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
				_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			};
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(0), "the old game's values are no snapshot of the new one");

			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
			Assert.That(_sink.Snapshot, Does.Contain((PinMameOutputKind.Solenoid, 9, 0)));
		}

		[Test]
		public void AFullRingTheLastGameLeftDoesNotDropTheNewGamesFirstPulse()
		{
			Subscribe();
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize + 10; i++) {
				_outputs.Solenoid(1 + i % 10, i / 10 & 1);
			}
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Solenoid(20, 1);
			_outputs.Solenoid(20, 0);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_outputs.Poll(true);
			Assert.That(_sink.Changes.Where(e => e.Item1 == PinMameOutputKind.Solenoid && e.Item2 == 20), Is.EqualTo(new[] { (PinMameOutputKind.Solenoid, 20, 1), (PinMameOutputKind.Solenoid, 20, 0) }));
			Assert.That(_sink.Changes, Does.Contain((PinMameOutputKind.Overflow, PinMameRealtimeOutputs.OverflowOutputs, 10)), "the last game's loss is still reported");
		}

		[Test]
		public void ANewSinkAndANewGameTogetherForgetTheLastGamesMechs()
		{
			_outputs.MarkUserMechRegistered(1);
			Subscribe();
			_outputs.Mech(1, 100, 5);
			_outputs.Poll(true);

			// the game restarts while the receivers bind again, and the table registers the mech again
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.SetSink(_sink);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_outputs.MarkUserMechRegistered(1);
			_sink.Snapshot.Clear();
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Snapshot.Where(e => e.Item1 == PinMameOutputKind.Mech), Is.EqualTo(new[] { (PinMameOutputKind.Mech, 1, 0), (PinMameOutputKind.Mech, -1, 0) }));
		}

		[Test]
		public void LampsTheEndedGameStillHadWaitingAreDiscarded()
		{
			Subscribe();
			_outputs.Poll(true);
			Thread.Sleep(300);
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_reader.Lamps.Enqueue((11, 1));
			_outputs.ReadOnMainThread(lamps, gis);
			_outputs.EndSession();
			_outputs.ReadOnMainThread(lamps, gis);
			_outputs.Poll(false);
			Assert.That(_sink.Changes.Where(e => e.Item1 == PinMameOutputKind.Lamp), Is.Empty);
		}

		[Test]
		public void AFullEmulationRingIsReportedAndResynchronisesToTheLatestValues()
		{
			Subscribe();
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize + 100; i++) {
				_outputs.Solenoid(1 + i % 10, i / 10 & 1);
			}
			// a pulse that doesn't fit
			_outputs.Solenoid(20, 1);
			_outputs.Solenoid(20, 0);
			_outputs.Solenoid(5, 200);
			_outputs.Poll(true);

			var overflow = _sink.Changes.FindIndex(e => e.Item1 == PinMameOutputKind.Overflow);
			Assert.That(overflow, Is.EqualTo(PinMameRealtimeOutputs.EmulationRingSize - 10), "the ring's entries in order (the first round was off already), then the loss");
			Assert.That(_sink.Changes[overflow], Is.EqualTo((PinMameOutputKind.Overflow, PinMameRealtimeOutputs.OverflowOutputs, 103)));
			var expected = new Dictionary<int, int>();
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize + 100; i++) expected[1 + i % 10] = i / 10 & 1;
			expected[5] = 200;
			expected[20] = 0;
			var last = new Dictionary<int, int>();
			foreach (var (kind, number, value) in _sink.Changes) {
				if (kind == PinMameOutputKind.Solenoid) last[number] = value;
			}
			foreach (var (number, value) in expected) {
				Assert.That(last.TryGetValue(number, out var published) ? published : 0, Is.EqualTo(value), $"solenoid {number}");
			}

			// recording again
			_sink.Changes.Clear();
			_outputs.Solenoid(20, 1);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Solenoid, 20, 1) }));
		}

		[Test]
		public void AFullMainRingResynchronisesFromTheStateTable()
		{
			Subscribe();
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			for (var round = 0; round < 40; round++) {
				for (var number = 0; number < 1000; number++) _reader.Lamps.Enqueue((number, (round + number) & 1));
				_outputs.Poll(true);
			}
			_outputs.ReadOnMainThread(lamps, gis);
			// the last round left the even lamps on and the odd ones off; the main thread had dispatched nothing yet
			Assert.That(lamps, Has.Count.EqualTo(500));
			Assert.That(lamps.All(lamp => lamp.Value == 1 && lamp.Id % 2 == 0), Is.True);
		}

		[Test]
		public void WithoutASinkThePollDoesNothing()
		{
			_outputs.Solenoid(28, 1);
			_reader.Lamps.Enqueue((11, 1));
			_outputs.Poll(true);
			Assert.That(_reader.LampReads, Is.EqualTo(0));
			_outputs.SetSink(_sink);
			_outputs.Poll(true);
			// the solenoid's state is not lost: a new sink starts from the latest values
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Solenoid, 28, 1), (PinMameOutputKind.Lamp, 11, 1) }));
		}

		[Test]
		public void PollingDoesNotAllocate()
		{
			var sink = new CountingSink();
			_outputs.Prepare(Enumerable.Range(0, PinMameSwitchMatrix.Size).Select(i => PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Wpc, i)).ToArray(), Array.Empty<int>());
			_outputs.SetSink(sink);
			for (var i = 0; i < 3; i++) {
				_outputs.Poll(true);
			}
			var lamps = new List<PinMameOutputChange>(PinMameRealtimeOutputs.TableSize);
			var gis = new List<PinMameOutputChange>(PinMameRealtimeOutputs.MaxGIs);
			_reader.Repeat = true;

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 2000; i++) {
				_outputs.Solenoid(1 + i % 72, i & 255);
				_outputs.Mech(1, i, i & 7);
				_outputs.Switch(15, (i & 1) == 0);
				_reader.SetSwitch(33, (i & 2) == 0);
				sink.Requested = i % 500 == 0;
				_outputs.Poll(true);
				if (i % 16 == 0) {
					_outputs.ReadOnMainThread(lamps, gis);
				}
			}
			// an overflow and its resync
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize + 10; i++) {
				_outputs.Solenoid(1 + i % 72, i & 1);
			}
			_outputs.Poll(true);
			var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
			Assert.That(allocated, Is.EqualTo(0));
			Assert.That(sink.Count, Is.GreaterThan(2000));
		}

		[Test]
		public void TheNumberingFollowsTheHardwareGeneration()
		{
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x4), Is.EqualTo(PinMameSwitchNumbering.Wpc), "WPC DMD");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x80), Is.EqualTo(PinMameSwitchNumbering.Wpc), "WPC-95");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x0004000000000), Is.EqualTo(PinMameSwitchNumbering.Sequential), "Whitestar");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x0100000000000), Is.EqualTo(PinMameSwitchNumbering.Sequential), "SAM");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x0000000000100), Is.EqualTo(PinMameSwitchNumbering.Sequential), "System 11");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x0000000400000), Is.EqualTo(PinMameSwitchNumbering.Sequential), "Bally 35");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x0020000000000), Is.EqualTo(PinMameSwitchNumbering.Unknown), "GTS3 converts its own way");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0x0000200000000), Is.EqualTo(PinMameSwitchNumbering.Unknown), "GTS80 converts its own way");
			Assert.That(PinMameSwitchMatrix.NumberingOf(0), Is.EqualTo(PinMameSwitchNumbering.Unknown));
		}

		[Test]
		public void SwitchNumbersAndMatrixPositionsConvertBothWays()
		{
			foreach (var numbering in new[] { PinMameSwitchNumbering.Wpc, PinMameSwitchNumbering.Sequential }) {
				for (var index = 0; index < PinMameSwitchMatrix.Size; index++) {
					var number = PinMameSwitchMatrix.SwitchNumber(numbering, index);
					Assert.That(PinMameSwitchMatrix.TryIndex(numbering, number, out var back), Is.True, $"{numbering} {number}");
					Assert.That(back, Is.EqualTo(index));
				}
			}
			// as PinMAME converts them: wpc_m2sw and core_m2swSeq
			Assert.That(PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Wpc, 0), Is.EqualTo(1));
			Assert.That(PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Wpc, 8), Is.EqualTo(11));
			Assert.That(PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Wpc, 127), Is.EqualTo(158));
			Assert.That(PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Sequential, 0), Is.EqualTo(-7));
			Assert.That(PinMameSwitchMatrix.SwitchNumber(PinMameSwitchNumbering.Sequential, 8), Is.EqualTo(1));
			Assert.That(PinMameSwitchMatrix.LampNumber(PinMameSwitchNumbering.Wpc, 0), Is.EqualTo(11));
			Assert.That(PinMameSwitchMatrix.LampNumber(PinMameSwitchNumbering.Wpc, 63), Is.EqualTo(88));
			Assert.That(PinMameSwitchMatrix.LampNumber(PinMameSwitchNumbering.Sequential, 0), Is.EqualTo(1));
			Assert.That(PinMameSwitchMatrix.LampNumber(PinMameSwitchNumbering.Sequential, 63), Is.EqualTo(64));
			Assert.That(PinMameSwitchMatrix.TryIndex(PinMameSwitchNumbering.Sequential, 121, out _), Is.False);
			Assert.That(PinMameSwitchMatrix.TryIndex(PinMameSwitchNumbering.Sequential, -8, out _), Is.False);
			Assert.That(PinMameSwitchMatrix.TryIndex(PinMameSwitchNumbering.Unknown, 11, out _), Is.False);
		}

		[Test]
		public void AValueThatDidNotChangeForALongRunDoesNotHideTheNextOne()
		{
			Subscribe();
			_outputs.Solenoid(5, 1);
			_outputs.Poll(true);
			// more than 2^30 entries go through the ring while the solenoid stays on, with the poll refreshing the orders
			for (var step = 0; step < 6; step++) {
				AdvanceRing(1L << 28);
				for (var poll = 0; poll < 1024; poll++) {
					_outputs.Poll(true);
				}
			}
			_outputs.Solenoid(5, 0);
			_outputs.Poll(true);

			// a receiver that starts now gets the solenoid's latest value
			var late = new RecordingSink { Requested = true };
			_outputs.SetSink(late);
			_outputs.Poll(true);
			Assert.That(late.Snapshot, Does.Contain((PinMameOutputKind.Solenoid, 5, 0)));
		}

		/// <summary>Moves the empty ring ahead as if that many entries had gone through it.</summary>
		private void AdvanceRing(long entries)
		{
			var enqueue = Field("_enqueuePosition");
			var dequeue = Field("_dequeuePosition");
			var position = (long)enqueue.GetValue(_outputs);
			Assert.That((long)dequeue.GetValue(_outputs), Is.EqualTo(position));
			position += entries;
			enqueue.SetValue(_outputs, position);
			dequeue.SetValue(_outputs, position);
			var ring = (Array)Field("_ring").GetValue(_outputs);
			for (var offset = 0; offset < ring.Length; offset++) {
				var next = position + offset;
				var index = (int)(next % ring.Length);
				var slot = ring.GetValue(index);
				slot.GetType().GetField("Sequence").SetValue(slot, next);
				ring.SetValue(slot, index);
			}
		}

		[Test]
		public void ARestartWhileTheMainThreadLagsStillDispatchesTheNewGamesLamps()
		{
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_reader.Lamps.Enqueue((11, 1));
			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(lamps.Select(l => (l.Id, l.Value)), Is.EqualTo(new[] { (11, 1) }));

			// the main thread stalls while the game runs on, until it restarts, and the new game turns lamp 11 on again
			Subscribe();
			for (var round = 0; round < PinMameRealtimeOutputs.MainRingSize / 1000 + 1; round++) {
				for (var number = 20; number < 1020; number++) {
					_reader.Lamps.Enqueue((number, round & 1));
				}
				_outputs.Poll(true);
			}
			_outputs.EndSession();
			_outputs.BeginRun();
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_reader.Lamps.Enqueue((11, 1));
			_outputs.Poll(true);

			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(lamps.Select(l => (l.Id, l.Value)), Does.Contain((11, 1)));
		}

		[Test]
		public void ASwitchReadBackAfterALongRunIsNotReplayedByAnOverflow()
		{
			_outputs.Prepare(new[] { 33 }, Array.Empty<int>());
			Subscribe();
			// the engine closes switch 33, then the game opens it itself, which the poll reads back
			_outputs.Switch(33, true);
			_reader.SetSwitch(33, true);
			_outputs.Poll(true);
			_reader.SetSwitch(33, false);
			_outputs.Poll(true);
			Assert.That(_sink.Changes, Is.EqualTo(new[] { (PinMameOutputKind.Switch, 33, 1), (PinMameOutputKind.Switch, 33, 0) }));
			_sink.Changes.Clear();

			// far enough that an order left unrefreshed would wrap past the feed's
			for (var step = 0; step < 6; step++) {
				AdvanceRing(1L << 28);
				for (var poll = 0; poll < 1024; poll++) {
					_outputs.Poll(true);
				}
			}
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize + 10; i++) {
				_outputs.Solenoid(40, i & 1);
			}
			_outputs.Poll(true);
			_outputs.Poll(true);
			Assert.That(_sink.Changes.Where(e => e.Item1 == PinMameOutputKind.Switch), Is.Empty);
		}

		[Test]
		public void ARestartThatFitTheMainRingBeforeItOverflowedStillDispatchesTheNewGamesLamps()
		{
			var lamps = new List<PinMameOutputChange>();
			var gis = new List<PinMameOutputChange>();
			_reader.Lamps.Enqueue((11, 1));
			_outputs.ReadOnMainThread(lamps, gis);

			// the main thread stalls; the ring has room for the restart's markers, then overflows with the new game's lamps
			Subscribe();
			var fill = PinMameRealtimeOutputs.MainRingSize - 2;
			for (var number = 0; number < fill; number++) {
				_reader.Lamps.Enqueue((20 + number % 40, number / 40 & 1));
			}
			while (_reader.Lamps.Count > 0) {
				_outputs.Poll(true);
			}
			_outputs.EndSession();
			_outputs.BeginRun();
			_outputs.BeginSession(PinMameSwitchNumbering.Wpc);
			_outputs.Prepare(Array.Empty<int>(), Array.Empty<int>());
			_reader.Lamps.Enqueue((11, 1));
			_reader.Lamps.Enqueue((12, 1));
			_outputs.Poll(true);

			_outputs.ReadOnMainThread(lamps, gis);
			Assert.That(lamps.Select(l => (l.Id, l.Value)), Does.Contain((11, 1)));
		}

		[Test]
		public void AValueDroppedWhileTheRingReopensIsRecovered()
		{
			Subscribe();
			for (var i = 0; i < PinMameRealtimeOutputs.EmulationRingSize + 10; i++) {
				_outputs.Solenoid(40, i & 1);
			}
			// as the poll reopens the ring, a producer that passed the open check reserves a slot, and another one, still
			// seeing the ring full, drops coil 28's change
			var done = false;
			(long position, int order) stalled = default;
			_sink.OnChange = () => {
				if (!done && _sink.Changes[_sink.Changes.Count - 1].Item1 == PinMameOutputKind.Overflow) {
					done = true;
					stalled = ReserveSlot();
					var latest = (long[])Field("_latestSolenoids").GetValue(_outputs);
					var order = (int)((long)Field("_enqueuePosition").GetValue(_outputs) * 2);
					latest[28] = (long)order << 32 | 1u;
				}
			};
			_outputs.Poll(true);
			FinishSlot(stalled, PinMameOutputKind.Solenoid, 41, 1);
			_outputs.Poll(true);
			Assert.That(done, Is.True);
			Assert.That(_sink.Changes, Does.Contain((PinMameOutputKind.Solenoid, 28, 1)));
		}

		/// <summary>Polls with a clock that moves only when the test moves it.</summary>
		private void UseClock()
		{
			_now = Stopwatch.Frequency * 10;
			_outputs = new PinMameRealtimeOutputs(_reader, () => _now);
		}

		private void Subscribe()
		{
			_outputs.SetSink(_sink);
			_sink.Requested = true;
			_outputs.Poll(true);
			Assert.That(_sink.Boundaries, Is.EqualTo(1));
			_sink.Snapshot.Clear();
			_sink.Changes.Clear();
			_sink.Boundaries = 0;
		}

		/// <summary>Takes the next ring slot like a producer that is preempted before it writes the entry.</summary>
		private (long position, int order) ReserveSlot()
		{
			var enqueue = Field("_enqueuePosition");
			var position = (long)enqueue.GetValue(_outputs);
			enqueue.SetValue(_outputs, position + 1);
			// the order the slot's position gives the entry
			return (position, (int)(position * 2 + 1));
		}

		/// <summary>The stalled producer writes its entry.</summary>
		private void FinishSlot((long position, int order) stalled, PinMameOutputKind kind, int number, int value)
		{
			var ring = (Array)Field("_ring").GetValue(_outputs);
			var index = (int)(stalled.position % ring.Length);
			var slot = ring.GetValue(index);
			var type = slot.GetType();
			type.GetField("Epoch").SetValue(slot, Field("_epoch").GetValue(_outputs));
			type.GetField("Order").SetValue(slot, stalled.order);
			type.GetField("Kind").SetValue(slot, (int)kind);
			type.GetField("Number").SetValue(slot, number);
			type.GetField("Value").SetValue(slot, value);
			type.GetField("Sequence").SetValue(slot, stalled.position + 1);
			ring.SetValue(slot, index);
		}

		private static FieldInfo Field(string name) => typeof(PinMameRealtimeOutputs).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);

		private static IEnumerable<(int, int)> Pairs(IEnumerable<PinMameOutputChange> changes) => changes.Select(change => (change.Id, change.Value));

		private sealed class FakeReader : IPinMameOutputReader
		{
			private const int Offset = 8;
			public readonly Queue<(int number, int value)> Lamps = new Queue<(int, int)>();
			public readonly Queue<(int number, int value)> GIs = new Queue<(int, int)>();
			public readonly HashSet<int> Invalid = new HashSet<int>();
			public PinMameSwitchNumbering? Validate;
			public int LampReads, SwitchReads;
			public bool Repeat;
			private readonly bool[] _switches = new bool[2048 + Offset];
			private readonly bool[] _glitch = new bool[2048 + Offset];
			private int _tick;

			public void SetSwitch(int number, bool isClosed) => _switches[number + Offset] = isClosed;
			public void GlitchOnce(int number) => _glitch[number + Offset] = true;

			public int ReadChangedLamps(int[] numbers, int[] values)
			{
				LampReads++;
				if (Repeat) {
					// lamp 11 blinks, lamp 12 dims, with no queue involved
					_tick++;
					numbers[0] = 11; values[0] = _tick & 1;
					numbers[1] = 12; values[1] = _tick & 255;
					return 2;
				}
				return Drain(Lamps, numbers, values);
			}

			public int ReadChangedGIs(int[] numbers, int[] values) => Repeat ? 0 : Drain(GIs, numbers, values);

			public bool ReadSwitch(int number)
			{
				SwitchReads++;
				if (Validate.HasValue && !PinMameSwitchMatrix.TryIndex(Validate.Value, number, out _)) {
					Invalid.Add(number);
					return false;
				}
				if (_glitch[number + Offset]) {
					_glitch[number + Offset] = false;
					return !_switches[number + Offset];
				}
				return _switches[number + Offset];
			}

			private static int Drain(Queue<(int number, int value)> queue, int[] numbers, int[] values)
			{
				var count = 0;
				while (queue.Count > 0 && count < numbers.Length) {
					var (number, value) = queue.Dequeue();
					numbers[count] = number;
					values[count] = value;
					count++;
				}
				return count;
			}
		}

		private sealed class RecordingSink : IPinMameOutputSink
		{
			public readonly List<(PinMameOutputKind, int, int)> Snapshot = new List<(PinMameOutputKind, int, int)>();
			public readonly List<(PinMameOutputKind, int, int)> Changes = new List<(PinMameOutputKind, int, int)>();
			public int Boundaries, Aborts, BeginCalls;
			public bool Requested;
			/// <summary>Throws on this snapshot value (counted from 1), once.</summary>
			public int ThrowOnSnapshotValue;
			public Action OnSnapshotValue;
			public Action OnChange;

			public bool BeginSnapshot()
			{
				BeginCalls++;
				var requested = Requested;
				Requested = false;
				return requested;
			}

			public void SnapshotValue(PinMameOutputKind kind, int number, int value)
			{
				Snapshot.Add((kind, number, value));
				OnSnapshotValue?.Invoke();
				if (ThrowOnSnapshotValue > 0 && --ThrowOnSnapshotValue == 0) {
					throw new InvalidOperationException("receiver failed");
				}
			}

			public void EndSnapshot() => Boundaries++;
			public void AbortSnapshot() => Aborts++;
			public void OutputChanged(PinMameOutputKind kind, int number, int value)
			{
				Changes.Add((kind, number, value));
				OnChange?.Invoke();
			}
		}

		private sealed class CountingSink : IPinMameOutputSink
		{
			public int Count;
			public bool Requested;
			public bool BeginSnapshot() => Requested;
			public void SnapshotValue(PinMameOutputKind kind, int number, int value) => Count++;
			public void EndSnapshot() { }
			public void AbortSnapshot() { }
			public void OutputChanged(PinMameOutputKind kind, int number, int value) => Count++;
		}
	}
}
