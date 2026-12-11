using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace VisualPinball.Engine.PinMAME.Test
{
	[TestFixture]
	public class PinMameSharedOutputStateTests
	{
		private sealed class TestTripleBufferSlot
		{
			public readonly IntPtr CoilKey;
			public readonly IntPtr LampKey;
			public readonly IntPtr GiKey;

			public readonly (int id, byte active)[] Coils;
			public readonly (int id, float value)[] Lamps;
			public readonly (int id, float value)[] Gis;

			public int CoilCount;
			public int LampCount;
			public int GiCount;
			public long PublishSequence;
			public int PhysicsStateVersion;

			public int CoilWrites;
			public int LampWrites;
			public int GiWrites;

			public TestTripleBufferSlot(int slotId, int coilCap = 64, int lampCap = 256, int giCap = 8)
			{
				CoilKey = new IntPtr(slotId * 0x1000 + 1);
				LampKey = new IntPtr(slotId * 0x1000 + 2);
				GiKey = new IntPtr(slotId * 0x1000 + 3);
				Coils = new (int, byte)[coilCap];
				Lamps = new (int, float)[lampCap];
				Gis = new (int, float)[giCap];
			}

			public void SimulateSimulationThreadZeroCountsAndWrite(PinMameSharedOutputState state, ref long globalPublishSequence)
			{
				// Mirrors SimulationThread.cs:1479-1489 + SimulationState.PublishWriteBuffer().
				CoilCount = 0;
				LampCount = 0;
				GiCount = 0;
				var target = new SlotTarget(this);
				state.WriteTo(ref target, out CoilCount, out LampCount, out GiCount);
				PhysicsStateVersion++;
				PublishSequence = ++globalPublishSequence;
			}

			public void SimulateSimulationOnlyRestart()
			{
				// Mirrors StopSimulation + StartSimulation recreating a newly zeroed slot
				// at the exact same native addresses without restarting PinMAME.
				Array.Clear(Coils, 0, Coils.Length);
				Array.Clear(Lamps, 0, Lamps.Length);
				Array.Clear(Gis, 0, Gis.Length);
				CoilCount = 0;
				LampCount = 0;
				GiCount = 0;
				PublishSequence = 0;
				PhysicsStateVersion = 0;
			}
		}

		private struct SlotTarget : ISharedOutputTarget
		{
			private readonly TestTripleBufferSlot _slot;

			public SlotTarget(TestTripleBufferSlot slot) => _slot = slot;

			public IntPtr CoilBufferKey => _slot.CoilKey;
			public int CoilCapacity => _slot.Coils.Length;
			public IntPtr LampBufferKey => _slot.LampKey;
			public int LampCapacity => _slot.Lamps.Length;
			public IntPtr GiBufferKey => _slot.GiKey;
			public int GiCapacity => _slot.Gis.Length;
			public long SnapshotPublishSequence => _slot.PublishSequence;
			public int SnapshotPhysicsStateVersion => _slot.PhysicsStateVersion;

			public void WriteCoil(int index, int id, byte isActive)
			{
				_slot.Coils[index] = (id, isActive);
				_slot.CoilWrites++;
			}

			public void WriteLamp(int index, int id, float value)
			{
				_slot.Lamps[index] = (id, value);
				_slot.LampWrites++;
			}

			public void WriteGi(int index, int id, float value)
			{
				_slot.Gis[index] = (id, value);
				_slot.GiWrites++;
			}
		}

		[Test]
		public void TripleBufferRotationsRestoreCountsWithoutRewritingUnchangedCategories()
		{
			var state = new PinMameSharedOutputState();
			var slots = new[] {
				new TestTripleBufferSlot(1),
				new TestTripleBufferSlot(2),
				new TestTripleBufferSlot(3),
			};

			state.SetCoil(5, true);
			state.SetLamp(11, 255f);
			state.SetLamp(22, 128f);
			state.SetGi(0, 8f);

			long publishSeq = 0;

			// First full rotation: each of the 3 triple-buffer slots receives the snapshot once.
			foreach (var slot in slots) {
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
				Assert.That(slot.CoilCount, Is.EqualTo(1));
				Assert.That(slot.LampCount, Is.EqualTo(2));
				Assert.That(slot.GiCount, Is.EqualTo(1));
				Assert.That(slot.Coils[0], Is.EqualTo((5, (byte)1)));
				Assert.That(slot.Lamps[0], Is.EqualTo((11, 255f)));
				Assert.That(slot.Lamps[1], Is.EqualTo((22, 128f)));
				Assert.That(slot.Gis[0], Is.EqualTo((0, 8f)));
			}

			// Second and third rotations with NO changes: zero counts restored to exact values with 0 array writes.
			for (var round = 0; round < 3; round++) {
				foreach (var slot in slots) {
					var prevCoilWrites = slot.CoilWrites;
					var prevLampWrites = slot.LampWrites;
					var prevGiWrites = slot.GiWrites;

					slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);

					Assert.That(slot.CoilCount, Is.EqualTo(1));
					Assert.That(slot.LampCount, Is.EqualTo(2));
					Assert.That(slot.GiCount, Is.EqualTo(1));
					Assert.That(slot.CoilWrites, Is.EqualTo(prevCoilWrites));
					Assert.That(slot.LampWrites, Is.EqualTo(prevLampWrites));
					Assert.That(slot.GiWrites, Is.EqualTo(prevGiWrites));
				}
			}

			// Mutate ONLY a GI string: coils and lamps must NOT be rewritten across any slot.
			state.SetGi(0, 4f);
			foreach (var slot in slots) {
				var prevCoilWrites = slot.CoilWrites;
				var prevLampWrites = slot.LampWrites;
				var prevGiWrites = slot.GiWrites;

				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);

				Assert.That(slot.CoilCount, Is.EqualTo(1));
				Assert.That(slot.LampCount, Is.EqualTo(2));
				Assert.That(slot.GiCount, Is.EqualTo(1));
				Assert.That(slot.Gis[0], Is.EqualTo((0, 4f)));
				Assert.That(slot.CoilWrites, Is.EqualTo(prevCoilWrites));
				Assert.That(slot.LampWrites, Is.EqualTo(prevLampWrites));
				Assert.That(slot.GiWrites, Is.EqualTo(prevGiWrites + 1));
			}
		}

		[Test]
		public void SimulationOnlyRestartWithReusedNativeAddressesRewritesZeroedSlots()
		{
			var state = new PinMameSharedOutputState();
			var slots = new[] {
				new TestTripleBufferSlot(1),
				new TestTripleBufferSlot(2),
				new TestTripleBufferSlot(3),
			};
			long publishSeq = 0;

			state.SetCoil(3, true);
			state.SetLamp(11, 200f);
			state.SetGi(0, 6f);
			foreach (var slot in slots) {
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
			}

			// StopSimulation + StartSimulation recreates zeroed buffers at identical addresses
			// without calling Clear() or InvalidateSnapshotCache().
			publishSeq = 0;
			foreach (var slot in slots) {
				slot.SimulateSimulationOnlyRestart();
				var prevLampWrites = slot.LampWrites;
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);

				Assert.That(slot.CoilCount, Is.EqualTo(1));
				Assert.That(slot.LampCount, Is.EqualTo(1));
				Assert.That(slot.GiCount, Is.EqualTo(1));
				Assert.That(slot.Coils[0], Is.EqualTo((3, (byte)1)));
				Assert.That(slot.Lamps[0], Is.EqualTo((11, 200f)));
				Assert.That(slot.Gis[0], Is.EqualTo((0, 6f)));
				Assert.That(slot.LampWrites, Is.EqualTo(prevLampWrites + 1));
			}
		}

		[Test]
		public void ClearPropagatesLegitimateZeroCountsAcrossAllTripleBufferSlots()
		{
			var state = new PinMameSharedOutputState();
			var slots = new[] {
				new TestTripleBufferSlot(1),
				new TestTripleBufferSlot(2),
				new TestTripleBufferSlot(3),
			};

			long publishSeq = 0;
			state.SetCoil(1, true);
			state.SetLamp(11, 1f);
			state.SetGi(0, 8f);
			foreach (var slot in slots) {
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
				Assert.That(slot.CoilCount, Is.EqualTo(1));
				Assert.That(slot.LampCount, Is.EqualTo(1));
				Assert.That(slot.GiCount, Is.EqualTo(1));
			}

			// Reset game state: every rotated slot must publish exact zero counts.
			state.Clear();
			for (var round = 0; round < 2; round++) {
				foreach (var slot in slots) {
					slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
					Assert.That(slot.CoilCount, Is.EqualTo(0));
					Assert.That(slot.LampCount, Is.EqualTo(0));
					Assert.That(slot.GiCount, Is.EqualTo(0));
				}
			}

			// Subsequent writes after reset populate cleanly.
			state.SetLamp(42, 0.5f);
			foreach (var slot in slots) {
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
				Assert.That(slot.CoilCount, Is.EqualTo(0));
				Assert.That(slot.LampCount, Is.EqualTo(1));
				Assert.That(slot.Lamps[0], Is.EqualTo((42, 0.5f)));
				Assert.That(slot.GiCount, Is.EqualTo(0));
			}
		}

		[Test]
		public void InvalidateSnapshotCacheRewritesSlotsWithReusedAddressesWithoutLosingValues()
		{
			var state = new PinMameSharedOutputState();
			var slot = new TestTripleBufferSlot(1);
			long publishSeq = 0;
			state.SetLamp(11, 0.75f);
			slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
			Assert.That(slot.LampWrites, Is.EqualTo(1));

			// Force rewrite via InvalidateSnapshotCache even with continuing publish sequence.
			slot.Lamps[0] = (0, 0f);
			state.InvalidateSnapshotCache();
			slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);

			Assert.That(slot.LampCount, Is.EqualTo(1));
			Assert.That(slot.Lamps[0], Is.EqualTo((11, 0.75f)));
			Assert.That(slot.LampWrites, Is.EqualTo(2));
		}

		[Test]
		public void RespectsSnapshotCapacityLimitsAndOutOfRangeIds()
		{
			var state = new PinMameSharedOutputState();
			var smallSlot = new TestTripleBufferSlot(1, coilCap: 2, lampCap: 3, giCap: 1);
			long publishSeq = 0;

			state.SetCoil(-5, true);
			state.SetCoil(300, false);
			state.SetCoil(10, true);

			state.SetLamp(-1, 1f);
			state.SetLamp(5000, 2f);
			state.SetLamp(11, 3f);
			state.SetLamp(12, 4f);

			state.SetGi(100, 5f);
			state.SetGi(0, 6f);

			smallSlot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);

			Assert.That(smallSlot.CoilCount, Is.EqualTo(2));
			Assert.That(smallSlot.LampCount, Is.EqualTo(3));
			Assert.That(smallSlot.GiCount, Is.EqualTo(1));
			Assert.That(smallSlot.Coils[0], Is.EqualTo((-5, (byte)1)));
			Assert.That(smallSlot.Coils[1], Is.EqualTo((300, (byte)0)));
			Assert.That(smallSlot.Lamps[0], Is.EqualTo((-1, 1f)));
			Assert.That(smallSlot.Lamps[1], Is.EqualTo((5000, 2f)));
			Assert.That(smallSlot.Lamps[2], Is.EqualTo((11, 3f)));
			Assert.That(smallSlot.Gis[0], Is.EqualTo((100, 5f)));
		}

		[Test]
		public void SetLampsAndGisBatchesUpdatesAndSkipsUnchangedVersionBumps()
		{
			var state = new PinMameSharedOutputState();
			var v0 = state.OutputVersion;

			var lamps = new List<PinMameOutputChange> { new(11, 255), new(12, 0) };
			var gis = new List<PinMameOutputChange> { new(0, 8) };

			state.SetLampsAndGis(lamps, gis);
			var v1 = state.OutputVersion;
			Assert.That(v1, Is.EqualTo(v0 + 1));

			// Writing identical values must not bump OutputVersion.
			state.SetLampsAndGis(lamps, gis);
			Assert.That(state.OutputVersion, Is.EqualTo(v1));
		}

		[Test]
		public void ConcurrentMutationsAndTripleBufferRotationNeverMissFinalState()
		{
			var state = new PinMameSharedOutputState();
			var slots = new[] {
				new TestTripleBufferSlot(1),
				new TestTripleBufferSlot(2),
				new TestTripleBufferSlot(3),
			};

			const int iterations = 5000;
			var writerDone = 0;

			var coilWriter = Task.Run(() => {
				for (var i = 1; i <= iterations; i++) {
					state.SetCoil(i & 31, (i & 1) != 0);
				}
			});

			var lampWriter = Task.Run(() => {
				for (var i = 1; i <= iterations; i++) {
					state.SetLamp(1 + (i & 63), i);
					state.SetGi(i & 7, i);
				}
			});

			long publishSeq = 0;
			var simTask = Task.Run(() => {
				var idx = 0;
				while (Volatile.Read(ref writerDone) == 0) {
					slots[idx].SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
					idx = (idx + 1) % 3;
				}
			});

			try {
				Assert.That(Task.WaitAll(new[] { coilWriter, lampWriter }, TimeSpan.FromSeconds(10)), Is.True);
			} finally {
				Volatile.Write(ref writerDone, 1);
				simTask.Wait(TimeSpan.FromSeconds(10));
			}
			Assert.That(simTask.IsCompletedSuccessfully, Is.True);

			// Final rotation after writers finish: every slot must observe the exact final values.
			foreach (var slot in slots) {
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
				Assert.That(slot.CoilCount, Is.EqualTo(32));
				Assert.That(slot.LampCount, Is.EqualTo(64));
				Assert.That(slot.GiCount, Is.EqualTo(8));
			}

			// Verify specific final values on slot 0.
			var lampMap = new Dictionary<int, float>();
			for (var i = 0; i < slots[0].LampCount; i++) {
				lampMap[slots[0].Lamps[i].id] = slots[0].Lamps[i].value;
			}
			Assert.That(lampMap[1 + (iterations & 63)], Is.EqualTo((float)iterations));
		}

		[Test]
		public void IndexedMappingAndAppliedValueTablesHandleDirectAndOverflowIdsWithZeroAlloc()
		{
			var mappings = new PinMameIndexedMappingTable(PinMameSharedOutputState.LampTableSize);
			var applied = new PinMameAppliedValueTable(PinMameSharedOutputState.LampTableSize);

			mappings.Rebuild(new Dictionary<int, List<string>> {
				[11] = new() { "11", "l_bonus" },
				[3000] = new() { "3000" },
			});

			Assert.That(mappings.TryGetMappings(11, out var ids11), Is.True);
			Assert.That(ids11, Is.EqualTo(new[] { "11", "l_bonus" }));
			Assert.That(mappings.TryGetMappings(12, out _), Is.False);
			Assert.That(mappings.TryGetMappings(3000, out var ids3000), Is.True);
			Assert.That(ids3000, Is.EqualTo(new[] { "3000" }));

			// First application of 0f returns true (unset -> 0f), duplicate 0f returns false.
			Assert.That(applied.TryMarkChanged(11, 0f), Is.True);
			Assert.That(applied.TryMarkChanged(11, 0f), Is.False);
			Assert.That(applied.TryMarkChanged(11, 1f), Is.True);
			Assert.That(applied.TryMarkChanged(3000, 0.5f), Is.True);
			Assert.That(applied.TryMarkChanged(3000, 0.5f), Is.False);

			applied.Clear();
			Assert.That(applied.TryMarkChanged(11, 1f), Is.True);
			Assert.That(applied.TryMarkChanged(3000, 0.5f), Is.True);

			// Zero allocation check on steady-state direct lookups.
			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 2000; i++) {
				mappings.TryGetMappings(11, out _);
				applied.TryMarkChanged(11, (i & 1) == 0 ? 1f : 0f);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();
			Assert.That(after - before, Is.EqualTo(0));
		}

		[Test]
		public void SteadyStateWriteToAndBatchUpdateAllocateZeroBytes()
		{
			var state = new PinMameSharedOutputState();
			var slots = new[] {
				new TestTripleBufferSlot(1),
				new TestTripleBufferSlot(2),
				new TestTripleBufferSlot(3),
			};

			var lamps = new List<PinMameOutputChange> { new(11, 255), new(12, 128) };
			var gis = new List<PinMameOutputChange> { new(0, 8) };

			long publishSeq = 0;
			// Warm up all dense indices and slot caches.
			state.SetCoil(5, true);
			state.SetLampsAndGis(lamps, gis);
			foreach (var slot in slots) {
				slot.SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 2000; i++) {
				if ((i & 15) == 0) {
					lamps[0] = new PinMameOutputChange(11, i & 255);
					state.SetLampsAndGis(lamps, gis);
					state.SetCoil(5, (i & 16) != 0);
				}
				slots[i % 3].SimulateSimulationThreadZeroCountsAndWrite(state, ref publishSeq);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();

			Assert.That(after - before, Is.EqualTo(0));
		}
	}
}
