using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace VisualPinball.Engine.PinMAME.Test
{
	[TestFixture]
	public class PinMameCoilDispatchQueueTests
	{
		private sealed class TestFrame
		{
			public readonly string Id;
			public readonly byte[] RawBytes;
			public byte Marker => RawBytes[0];

			public TestFrame(string id, byte[] rawBytes)
			{
				Id = id;
				RawBytes = rawBytes;
			}
		}

		[Test]
		public void PreservesFifoEdgeOrderingAtomicMultiMappingFanOutAndNormalizedPwmIntensity()
		{
			var queue = new PinMameCoilDispatchQueue(capacity: 16);
			var aliases19 = new[] { "19", "c_game_on" };
			var coil28 = new[] { "28" };

			var pwmHalf = 128f / 255f;
			queue.Enqueue(19, aliases19, pwmHalf, out _, out var dropped);
			Assert.That(dropped, Is.False);

			// Rapid on/off pulse on coil 28.
			queue.Enqueue(28, coil28, 1f, out _, out _);
			queue.Enqueue(28, coil28, 0f, out _, out _);

			// Turn-off for solenoid 19.
			queue.Enqueue(19, aliases19, 0f, out var count, out _);
			Assert.That(count, Is.EqualTo(4));

			var observed = new List<(string id, float intensity)>();
			var drained = queue.Drain(c => {
				for (var i = 0; i < c.CoilIds.Length; i++) {
					observed.Add((c.CoilIds[i], c.Intensity));
				}
			});

			Assert.That(drained, Is.EqualTo(4));
			Assert.That(queue.Count, Is.EqualTo(0));
			Assert.That(observed, Is.EqualTo(new[] {
				("19", pwmHalf),
				("c_game_on", pwmHalf),
				("28", 1f),
				("28", 0f),
				("19", 0f),
				("c_game_on", 0f),
			}));
		}

		[Test]
		public void OverflowReconcilesEvictedOffEdgeAcrossAllAliasesSoNoDeviceStaysStuckOn()
		{
			var queue = new PinMameCoilDispatchQueue(capacity: 4);
			var aliases19 = new[] { "19", "c_game_on" };
			var flasher25 = new[] { "25" };

			// Step 1: coil 19 turns ON and is delivered normally.
			var deviceState = new Dictionary<string, float>();
			queue.Enqueue(19, aliases19, 1f, out _, out _);
			queue.Drain(c => {
				for (var i = 0; i < c.CoilIds.Length; i++) {
					deviceState[c.CoilIds[i]] = c.Intensity;
				}
			});
			Assert.That(deviceState["19"], Is.EqualTo(1f));
			Assert.That(deviceState["c_game_on"], Is.EqualTo(1f));

			// Step 2: coil 19 turns OFF, then 6 noisy events on coil 25 evict coil 19's OFF edge.
			queue.Enqueue(19, aliases19, 0f, out _, out var d0);
			Assert.That(d0, Is.False);
			var sawDrop = false;
			for (var i = 0; i < 6; i++) {
				queue.Enqueue(25, flasher25, (i & 1) == 0 ? 1f : 0f, out _, out var dropped);
				if (dropped) {
					sawDrop = true;
				}
			}
			Assert.That(sawDrop, Is.True);

			// Step 3: Drain delivers surviving coil 25 edges AND reconciles evicted coil 19 OFF across all aliases.
			queue.Drain(c => {
				for (var i = 0; i < c.CoilIds.Length; i++) {
					deviceState[c.CoilIds[i]] = c.Intensity;
				}
			});

			Assert.That(deviceState["19"], Is.EqualTo(0f));
			Assert.That(deviceState["c_game_on"], Is.EqualTo(0f));
			Assert.That(deviceState["25"], Is.EqualTo(0f));
			Assert.That(queue.Count, Is.EqualTo(0));
		}

		[Test]
		public void SharedSequenceMergePreservesExactCaptureOrderBetweenCoilsAndDisplays()
		{
			var sequence = new PinMameDispatchSequence();
			var displays = new PinMameDisplayDispatchQueue<int, TestFrame>(
				(id, _, bytes) => new TestFrame(id, bytes),
				pendingCapacityPerDisplay: 8,
				sequence: sequence);
			var coils = new PinMameCoilDispatchQueue(capacity: 16, sequence: sequence);

			var c1 = new[] { "1" };
			var c2 = new[] { "2" };

			displays.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			coils.Enqueue(1, c1, 1f, out _, out _);
			displays.TryEnqueueFrame(0, 0, 0, new byte[] { 10, 0, 0, 0 });
			coils.Enqueue(1, c1, 0f, out _, out _);
			coils.Enqueue(2, c2, 0.5f, out _, out _);
			displays.TryEnqueueFrame(0, 0, 0, new byte[] { 20, 0, 0, 0 });

			var log = new List<string>();
			PinMameSequencedDispatcher.Drain(
				sequence,
				displays,
				coils,
				cfg => log.Add($"cfg:{cfg.DisplayId}"),
				f => log.Add($"dmd:{f.Marker}"),
				c => log.Add($"coil:{c.CoilIds[0]}={c.Intensity.ToString(CultureInfo.InvariantCulture)}"));

			Assert.That(log, Is.EqualTo(new[] {
				"cfg:dmd0",
				"coil:1=1",
				"dmd:10",
				"coil:1=0",
				"coil:2=0.5",
				"dmd:20",
			}));
		}

		[Test]
		public void DisplayEvictionMidMergeNeverReversesNewerFrameAheadOfOlderCoil()
		{
			var sequence = new PinMameDispatchSequence();
			var displays = new PinMameDisplayDispatchQueue<int, TestFrame>(
				(id, _, bytes) => new TestFrame(id, bytes),
				pendingCapacityPerDisplay: 2,
				sequence: sequence);
			var coils = new PinMameCoilDispatchQueue(capacity: 1024, sequence: sequence);

			var c1 = new[] { "1" };
			displays.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			PinMameSequencedDispatcher.Drain(sequence, displays, coils, _ => { }, _ => { }, _ => { });

			// Concurrent stress through the actual PinMameSequencedDispatcher.Drain loop:
			// producer continuously floods a tiny 2-slot display queue interleaved with coils while
			// consumer drains. Every coil and display event carries an increasing sequence tag in
			// its payload; any reversal (newer display pulled ahead of an older coil on eviction)
			// immediately fails monotonicity.
			var producerDone = 0;
			Exception producerError = null;
			var lastDeliveredTag = 0;
			var reversals = 0;
			var deliveredCoils = 0;
			var deliveredFrames = 0;

			var producer = Task.Run(() => {
				try {
					var buf = new byte[4];
					for (var step = 1; step <= 4000; step++) {
						if ((step % 3) == 0) {
							coils.Enqueue(1, c1, step, out _, out _);
						} else {
							BitConverter.TryWriteBytes(buf, step);
							displays.TryEnqueueFrame(0, 0, 0, buf);
						}
					}
				} catch (Exception e) {
					producerError = e;
				} finally {
					Volatile.Write(ref producerDone, 1);
				}
			});

			Action<PinMameDisplayConfigEvent> onCfg = _ => { };
			Action<TestFrame> onFrame = f => {
				// Re-verify monotonic ordering using the tag encoded in the frame.
				var tag = BitConverter.ToInt32(f.RawBytes, 0);
				if (tag < lastDeliveredTag) {
					reversals++;
				}
				lastDeliveredTag = tag;
				deliveredFrames++;
			};
			Action<PendingCoilDispatch> onCoil = c => {
				var tag = (int)c.Intensity;
				if (tag < lastDeliveredTag) {
					reversals++;
				}
				lastDeliveredTag = tag;
				deliveredCoils++;
			};

			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
			while (Volatile.Read(ref producerDone) == 0 && DateTime.UtcNow < deadline) {
				PinMameSequencedDispatcher.Drain(sequence, displays, coils, onCfg, onFrame, onCoil);
			}
			PinMameSequencedDispatcher.Drain(sequence, displays, coils, onCfg, onFrame, onCoil);

			Assert.That(producer.Wait(TimeSpan.FromSeconds(10)), Is.True);
			Assert.That(producerError, Is.Null);
			Assert.That(reversals, Is.EqualTo(0), "A newer display frame was dispatched ahead of an older coil.");
			Assert.That(deliveredCoils, Is.GreaterThan(0));
			Assert.That(deliveredFrames, Is.GreaterThan(0));
		}

		[Test]
		public void EvictedOffEdgeReconcilesEvenWhileNewEventsArrivePastDrainCeiling()
		{
			var sequence = new PinMameDispatchSequence();
			var displays = new PinMameDisplayDispatchQueue<int, TestFrame>(
				(id, _, bytes) => new TestFrame(id, bytes),
				pendingCapacityPerDisplay: 4,
				sequence: sequence);
			var coils = new PinMameCoilDispatchQueue(capacity: 2, sequence: sequence);

			var aliases19 = new[] { "19", "c_game_on" };
			var flasher25 = new[] { "25" };

			// Coil 19 turns OFF, then gets evicted by coil 25 events.
			coils.Enqueue(19, aliases19, 0f, out _, out _);
			coils.Enqueue(25, flasher25, 1f, out _, out _);
			coils.Enqueue(25, flasher25, 0f, out _, out var dropped);
			Assert.That(dropped, Is.True);

			// Capture Update() ceiling, THEN enqueue a brand-new coil 25 event past the ceiling
			// (ring stays physically non-empty after draining <= ceiling).
			var ceiling = sequence.Current;
			coils.Enqueue(25, flasher25, 1f, out _, out _);

			var observed19 = -1f;
			coils.DrainUpTo(ceiling, flushReconcile: true, c => {
				if (c.PinMameId == 19) {
					observed19 = c.Intensity;
				}
			});

			Assert.That(observed19, Is.EqualTo(0f), "Evicted OFF edge must reconcile even while newer events remain queued past ceiling.");

			// Also verify merge-drain reconciles evicted coil 19 (sequence before DMD 7) BEFORE DMD 7.
			displays.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			coils.Enqueue(19, aliases19, 0f, out _, out _);
			coils.Enqueue(25, flasher25, 0f, out _, out _);
			coils.Enqueue(25, flasher25, 1f, out _, out _);
			displays.TryEnqueueFrame(0, 0, 0, new byte[] { 7, 0, 0, 0 }); // last event == maxSequence

			var log = new List<string>();
			PinMameSequencedDispatcher.Drain(sequence, displays, coils, cfg => log.Add("cfg"), f => log.Add($"dmd:{f.Marker}"), c => log.Add($"coil:{c.PinMameId}={c.Intensity.ToString(CultureInfo.InvariantCulture)}"));
			var coil19Index = log.IndexOf("coil:19=0");
			var dmd7Index = log.IndexOf("dmd:7");
			Assert.That(coil19Index, Is.GreaterThanOrEqualTo(0));
			Assert.That(dmd7Index, Is.GreaterThan(coil19Index), "Evicted coil OFF must reconcile ahead of a later display frame.");
		}

		[Test]
		public void RepeatedEvictionOfSingleSolenoidDoesNotOverflowDirtyTrackingArray()
		{
			var sequence = new PinMameDispatchSequence();
			var queue = new PinMameCoilDispatchQueue(capacity: 1, sequence: sequence);
			var coil1 = new[] { "1" };
			var coil2 = new[] { "2" };

			// Keep coil 2 unresolved in the dirty list across all 400 partial drains so
			// _activeReconcileCount stays > 0 and _dirtyReconcileIds is NOT reset between cycles.
			// Without InDirtyList deduplication, cycle 256 on coil 1 throws IndexOutOfRangeException.
			queue.Enqueue(2, coil2, 0f, out _, out _);

			var lastCoil1 = -1f;
			var coil2Reconciled = -1f;
			for (var i = 0; i < 400; i++) {
				queue.Enqueue(1, coil1, i, out _, out _);
				queue.Enqueue(1, coil1, i + 0.5f, out _, out var dropped);
				Assert.That(dropped, Is.True);
				queue.DrainUpTo(sequence.Current, flushReconcile: false, c => {
					if (c.PinMameId == 1) {
						lastCoil1 = c.Intensity;
					}
				});
			}

			// Final flush reconciles unresolved coil 2 and leaves zero pending work.
			queue.Drain(c => {
				if (c.PinMameId == 1) {
					lastCoil1 = c.Intensity;
				} else if (c.PinMameId == 2) {
					coil2Reconciled = c.Intensity;
				}
			});
			Assert.That(lastCoil1, Is.EqualTo(399.5f));
			Assert.That(coil2Reconciled, Is.EqualTo(0f));
			Assert.That(queue.Count, Is.EqualTo(0));
		}

		[Test]
		public void MergedDrainClearsCoilCountToZeroWhenLastDirtyCoilDrainsAheadOfDisplayConfig()
		{
			var sequence = new PinMameDispatchSequence();
			var displays = new PinMameDisplayDispatchQueue<int, TestFrame>(
				(id, _, bytes) => new TestFrame(id, bytes),
				pendingCapacityPerDisplay: 4,
				sequence: sequence);
			var coils = new PinMameCoilDispatchQueue(capacity: 1, sequence: sequence);

			var coil1 = new[] { "1" };
			// First entry evicted by second entry on same coil, followed by a display config.
			coils.Enqueue(1, coil1, 1f, out _, out _);
			coils.Enqueue(1, coil1, 0f, out _, out var dropped);
			Assert.That(dropped, Is.True);
			displays.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);

			var log = new List<string>();
			PinMameSequencedDispatcher.Drain(
				sequence,
				displays,
				coils,
				cfg => log.Add($"cfg:{cfg.DisplayId}"),
				_ => { },
				c => log.Add($"coil:{c.PinMameId}={c.Intensity}"));

			Assert.That(log, Is.EqualTo(new[] { "coil:1=0", "cfg:dmd0" }));
			Assert.That(coils.Count, Is.EqualTo(0), "Coil queue must not report phantom pending work once satisfied.");
		}

		[Test]
		public void ReconciledEvictedCoilPreservesCaptureOrderAheadOfSurvivingLaterCoilAndDisplay()
		{
			var sequence = new PinMameDispatchSequence();
			var displays = new PinMameDisplayDispatchQueue<int, TestFrame>(
				(id, _, bytes) => new TestFrame(id, bytes),
				pendingCapacityPerDisplay: 4,
				sequence: sequence);
			var coils = new PinMameCoilDispatchQueue(capacity: 1, sequence: sequence);

			// seq 1: display config
			displays.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			// seq 2: coil A (will be evicted by coil B)
			coils.Enqueue(10, new[] { "cA" }, 1f, out _, out _);
			// seq 3: coil B (survives in 1-entry ring, evicting coil A into reconciliation)
			coils.Enqueue(11, new[] { "cB" }, 1f, out _, out var dropped);
			Assert.That(dropped, Is.True);
			// seq 4: display frame
			displays.TryEnqueueFrame(0, 1, 1, new byte[] { 4, 0, 0, 0 });

			var log = new List<string>();
			PinMameSequencedDispatcher.Drain(
				sequence,
				displays,
				coils,
				cfg => log.Add($"cfg:{cfg.DisplayId}"),
				f => log.Add($"dmd:{f.Marker}"),
				c => log.Add($"coil:{c.CoilIds[0]}@{c.Sequence}"));

			Assert.That(log, Is.EqualTo(new[] { "cfg:dmd0", "coil:cA@2", "coil:cB@3", "dmd:4" }));
		}

		[Test]
		public void ThrowingSubscriberDoesNotPreventRemainingCoilsFromDraining()
		{
			var queue = new PinMameCoilDispatchQueue(capacity: 8);
			queue.Enqueue(1, new[] { "1" }, 1f, out _, out _);
			queue.Enqueue(2, new[] { "2" }, 0.5f, out _, out _);
			queue.Enqueue(3, new[] { "3" }, 0f, out _, out _);

			var errors = 0;
			var ids = new List<string>();
			queue.Drain(
				c => {
					ids.Add(c.CoilIds[0]);
					if (c.CoilIds[0] == "2") {
						throw new InvalidOperationException("subscriber failed");
					}
				},
				_ => errors++);

			Assert.That(errors, Is.EqualTo(1));
			Assert.That(ids, Is.EqualTo(new[] { "1", "2", "3" }));
		}

		[Test]
		public void ConcurrentProducerAndConsumerMaintainOrderAndZeroLossWithinCapacity()
		{
			var queue = new PinMameCoilDispatchQueue(capacity: 4096);
			var idArrays = new string[32][];
			for (var i = 0; i < idArrays.Length; i++) {
				idArrays[i] = new[] { i.ToString() };
			}

			const int totalEvents = 20000;
			var producerDone = 0;
			var cancelProducer = 0;
			Exception producerError = null;
			var received = 0;
			var outOfOrder = 0;

			var producer = Task.Run(() => {
				try {
					for (var i = 0; i < totalEvents && Volatile.Read(ref cancelProducer) == 0; i++) {
						while (queue.Count > 3000 && Volatile.Read(ref cancelProducer) == 0) {
							Thread.Yield();
						}
						if (Volatile.Read(ref cancelProducer) != 0) {
							break;
						}
						queue.Enqueue(i & 31, idArrays[i & 31], i, out _, out _);
					}
				} catch (Exception e) {
					producerError = e;
				} finally {
					Volatile.Write(ref producerDone, 1);
				}
			});

			Action<PendingCoilDispatch> onCoil = c => {
				if ((int)c.Intensity != received) {
					outOfOrder++;
				}
				received++;
			};

			try {
				var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
				while ((Volatile.Read(ref producerDone) == 0 || queue.Count > 0) && DateTime.UtcNow < deadline) {
					if (queue.Drain(onCoil) == 0) {
						Thread.Yield();
					}
				}
				Assert.That(producer.Wait(TimeSpan.FromSeconds(10)), Is.True);
			} finally {
				Volatile.Write(ref cancelProducer, 1);
				producer.Wait(TimeSpan.FromSeconds(2));
			}

			Assert.That(producerError, Is.Null);
			Assert.That(outOfOrder, Is.EqualTo(0));
			Assert.That(received, Is.EqualTo(totalEvents));
		}

		[Test]
		public void SteadyStateEnqueueAndDrainAllocateZeroBytes()
		{
			var queue = new PinMameCoilDispatchQueue(capacity: 64);
			var aliases19 = new[] { "19", "c_game_on" };
			var lastIntensity = 0f;
			Action<PendingCoilDispatch> onCoil = c => { lastIntensity = c.Intensity; };
			Action<Exception> onError = _ => { };

			// Warm up.
			for (var i = 0; i < 64; i++) {
				queue.Enqueue(19, aliases19, 1f, out _, out _);
				queue.Enqueue(19, aliases19, 0.5f, out _, out _);
				queue.Drain(onCoil, onError);
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 2000; i++) {
				queue.Enqueue(19, aliases19, 1f, out _, out _);
				queue.Enqueue(19, aliases19, 0.5f, out _, out _);
				queue.Drain(onCoil, onError);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();

			Assert.That(lastIntensity, Is.EqualTo(0.5f));
			Assert.That(after - before, Is.EqualTo(0));
		}

		[Test]
		public void ReconciledOverflowDrainsAllocateZeroBytes()
		{
			var queue = new PinMameCoilDispatchQueue(capacity: 4);
			var ids = new string[12][];
			for (var i = 0; i < ids.Length; i++) {
				ids[i] = new[] { $"c{i}" };
			}

			long lastSequence = 0;
			var outOfOrder = 0;
			var totalDrained = 0;
			Action<PendingCoilDispatch> onCoil = c => {
				if (c.Sequence <= lastSequence) {
					outOfOrder++;
				}
				lastSequence = c.Sequence;
				totalDrained++;
			};

			// Warm up scratch growth and heapsort JIT across multi-coil reconciliation batches.
			for (var i = 0; i < 64; i++) {
				for (var c = 0; c < ids.Length; c++) {
					queue.Enqueue(c + 1, ids[c], (c & 1) == 0 ? 1f : 0f, out _, out _);
				}
				queue.Drain(onCoil);
			}

			totalDrained = 0;
			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 1000; i++) {
				for (var c = 0; c < ids.Length; c++) {
					queue.Enqueue(c + 1, ids[c], (c & 1) == 0 ? 1f : 0f, out _, out _);
				}
				queue.Drain(onCoil);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();

			Assert.That(totalDrained, Is.EqualTo(1000 * ids.Length));
			Assert.That(outOfOrder, Is.EqualTo(0));
			Assert.That(after - before, Is.EqualTo(0));
		}
	}
}
