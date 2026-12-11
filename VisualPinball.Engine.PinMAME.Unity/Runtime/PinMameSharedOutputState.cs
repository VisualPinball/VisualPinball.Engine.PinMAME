// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
// GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License
// along with this program. If not, see <https://www.gnu.org/licenses/>.

// ReSharper disable CheckNamespace

using System;
using System.Collections.Generic;
using System.Threading;

namespace VisualPinball.Engine.PinMAME
{
	/// <summary>
	/// Allocation-free sink for writing PinMAME coil, lamp, and GI snapshots into a triple-buffered
	/// simulation snapshot.
	/// </summary>
	internal interface ISharedOutputTarget
	{
		IntPtr CoilBufferKey { get; }
		int CoilCapacity { get; }
		IntPtr LampBufferKey { get; }
		int LampCapacity { get; }
		IntPtr GiBufferKey { get; }
		int GiCapacity { get; }
		long SnapshotPublishSequence { get; }
		int SnapshotPhysicsStateVersion { get; }
		void WriteCoil(int index, int id, byte isActive);
		void WriteLamp(int index, int id, float value);
		void WriteGi(int index, int id, float value);
	}

	/// <summary>
	/// Compact flat-indexed live output state for coils, lamps, and GI strings, paired with per-slot
	/// version caching for triple-buffered 1,000 Hz <c>WriteSharedState</c> calls.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Because <c>SimulationThread</c> clears <c>CoilCount</c>, <c>LampCount</c>, and <c>GICount</c>
	/// to zero before every <c>WriteSharedState</c> call while leaving the underlying triple-buffered
	/// <c>NativeArray</c> contents intact, this class tracks the last written version and counts per
	/// triple-buffer slot (keyed by buffer addresses and capacities). Unchanged ticks restore the
	/// slot's exact counts without acquiring any lock or copying arrays; changed ticks copy only the
	/// dirty category in O(active) without dictionary iteration.
	/// </para>
	/// </remarks>
	internal sealed class PinMameSharedOutputState
	{
		public const int CoilTableSize = 256;
		public const int LampTableSize = PinMameRealtimeOutputs.TableSize;
		public const int GiTableSize = 64;

		private const int InitialCoilCapacity = 64;
		private const int InitialLampCapacity = 256;
		private const int InitialGiCapacity = 16;
		private const int SlotCacheCapacity = 4;

		private struct SlotCache
		{
			public IntPtr CoilKey;
			public int CoilCapacity;
			public IntPtr LampKey;
			public int LampCapacity;
			public IntPtr GiKey;
			public int GiCapacity;
			public long OutputVersion;
			public long CoilVersion;
			public long LampVersion;
			public long GiVersion;
			public long LastPublishSequence;
			public int LastPhysicsStateVersion;
			public int CoilCount;
			public int LampCount;
			public int GiCount;

			public bool Matches(IntPtr coilKey, int coilCap, IntPtr lampKey, int lampCap, IntPtr giKey, int giCap)
			{
				return CoilKey == coilKey
				       && CoilCapacity == coilCap
				       && LampKey == lampKey
				       && LampCapacity == lampCap
				       && GiKey == giKey
				       && GiCapacity == giCap;
			}
		}

		private readonly object _lock = new();

		// Dense active coil arrays + flat O(1) ID -> dense index table.
		private readonly int[] _coilIndexById = new int[CoilTableSize];
		private Dictionary<int, int> _overflowCoilIndex;
		private int[] _activeCoilIds = new int[InitialCoilCapacity];
		private byte[] _activeCoilValues = new byte[InitialCoilCapacity];
		private int _activeCoilCount;

		// Dense active lamp arrays + flat O(1) ID -> dense index table.
		private readonly int[] _lampIndexById = new int[LampTableSize];
		private Dictionary<int, int> _overflowLampIndex;
		private int[] _activeLampIds = new int[InitialLampCapacity];
		private float[] _activeLampValues = new float[InitialLampCapacity];
		private int _activeLampCount;

		// Dense active GI arrays + flat O(1) ID -> dense index table.
		private readonly int[] _giIndexById = new int[GiTableSize];
		private Dictionary<int, int> _overflowGiIndex;
		private int[] _activeGiIds = new int[InitialGiCapacity];
		private float[] _activeGiValues = new float[InitialGiCapacity];
		private int _activeGiCount;

		// Monotonic versions (start at 1 so default zeroed SlotCache always misses initially).
		private long _outputVersion = 1;
		private long _coilVersion = 1;
		private long _lampVersion = 1;
		private long _giVersion = 1;

		// Simulation-thread-only per-slot cache (WriteTo is single-writer on the simulation thread).
		private readonly SlotCache[] _slotCaches = new SlotCache[SlotCacheCapacity];
		private int _slotCacheCount;
		private int _nextSlotEvictionIndex;

		public PinMameSharedOutputState()
		{
			FillMinusOne(_coilIndexById);
			FillMinusOne(_lampIndexById);
			FillMinusOne(_giIndexById);
		}

		public long OutputVersion => Volatile.Read(ref _outputVersion);

		public void SetCoil(int id, bool isActive)
		{
			var value = isActive ? (byte)1 : (byte)0;
			lock (_lock) {
				if (SetCoilLocked(id, value)) {
					_coilVersion++;
					Volatile.Write(ref _outputVersion, _outputVersion + 1);
				}
			}
		}

		public void SetLamp(int id, float value)
		{
			lock (_lock) {
				if (SetLampLocked(id, value)) {
					_lampVersion++;
					Volatile.Write(ref _outputVersion, _outputVersion + 1);
				}
			}
		}

		public void SetGi(int id, float value)
		{
			lock (_lock) {
				if (SetGiLocked(id, value)) {
					_giVersion++;
					Volatile.Write(ref _outputVersion, _outputVersion + 1);
				}
			}
		}

		public void SetLampsAndGis(List<PinMameOutputChange> changedLamps, List<PinMameOutputChange> changedGis)
		{
			var lampCount = changedLamps != null ? changedLamps.Count : 0;
			var giCount = changedGis != null ? changedGis.Count : 0;
			if (lampCount == 0 && giCount == 0) {
				return;
			}

			lock (_lock) {
				var lampsDirty = false;
				for (var i = 0; i < lampCount; i++) {
					var change = changedLamps[i];
					if (SetLampLocked(change.Id, change.Value)) {
						lampsDirty = true;
					}
				}

				var gisDirty = false;
				for (var i = 0; i < giCount; i++) {
					var change = changedGis[i];
					if (SetGiLocked(change.Id, change.Value)) {
						gisDirty = true;
					}
				}

				if (lampsDirty) {
					_lampVersion++;
				}
				if (gisDirty) {
					_giVersion++;
				}
				if (lampsDirty || gisDirty) {
					Volatile.Write(ref _outputVersion, _outputVersion + 1);
				}
			}
		}

		/// <summary>
		/// Clears all tracked live outputs in O(active) and advances all versions so every
		/// triple-buffer slot publishes fresh zero counts on its next write.
		/// </summary>
		public void Clear()
		{
			lock (_lock) {
				for (var i = 0; i < _activeCoilCount; i++) {
					var id = _activeCoilIds[i];
					if ((uint)id < CoilTableSize) {
						_coilIndexById[id] = -1;
					}
				}
				_overflowCoilIndex?.Clear();
				_activeCoilCount = 0;

				for (var i = 0; i < _activeLampCount; i++) {
					var id = _activeLampIds[i];
					if ((uint)id < LampTableSize) {
						_lampIndexById[id] = -1;
					}
				}
				_overflowLampIndex?.Clear();
				_activeLampCount = 0;

				for (var i = 0; i < _activeGiCount; i++) {
					var id = _activeGiIds[i];
					if ((uint)id < GiTableSize) {
						_giIndexById[id] = -1;
					}
				}
				_overflowGiIndex?.Clear();
				_activeGiCount = 0;

				_coilVersion++;
				_lampVersion++;
				_giVersion++;
				Volatile.Write(ref _outputVersion, _outputVersion + 1);
			}
		}

		/// <summary>
		/// Forces all snapshot slots to rewrite on their next <see cref="WriteTo{TTarget}"/> call
		/// without clearing live values (e.g., when a new <c>SimulationState</c> starts up).
		/// </summary>
		public void InvalidateSnapshotCache()
		{
			lock (_lock) {
				_coilVersion++;
				_lampVersion++;
				_giVersion++;
				Volatile.Write(ref _outputVersion, _outputVersion + 1);
			}
		}

		/// <summary>
		/// Writes the current output snapshot into <paramref name="target"/> and returns the exact
		/// counts residing in that slot. Simulation thread only.
		/// </summary>
		public void WriteTo<TTarget>(ref TTarget target, out int coilCount, out int lampCount, out int giCount)
			where TTarget : struct, ISharedOutputTarget
		{
			var coilKey = target.CoilBufferKey;
			var coilCap = target.CoilCapacity;
			var lampKey = target.LampBufferKey;
			var lampCap = target.LampCapacity;
			var giKey = target.GiBufferKey;
			var giCap = target.GiCapacity;

			if (coilKey == IntPtr.Zero && lampKey == IntPtr.Zero && giKey == IntPtr.Zero) {
				coilCount = 0;
				lampCount = 0;
				giCount = 0;
				return;
			}

			var slotIndex = FindOrAllocateSlot(coilKey, coilCap, lampKey, lampCap, giKey, giCap);
			ref var slot = ref _slotCaches[slotIndex];

			// Freshly allocated SimulationState slots start with PublishSequence == 0 and
			// PhysicsStateVersion == 0 (e.g., after StopSimulation + StartSimulation without a ROM
			// restart). Never reuse cached counts over a newly allocated or rolled-back slot even if
			// the allocator reused the exact same native addresses.
			var publishSequence = target.SnapshotPublishSequence;
			var physicsVersion = target.SnapshotPhysicsStateVersion;
			var isFreshOrResetSlot = (publishSequence == 0 && physicsVersion == 0)
			                         || publishSequence < slot.LastPublishSequence
			                         || physicsVersion < slot.LastPhysicsStateVersion;
			if (isFreshOrResetSlot) {
				slot.OutputVersion = 0;
				slot.CoilVersion = 0;
				slot.LampVersion = 0;
				slot.GiVersion = 0;
			}
			slot.LastPublishSequence = publishSequence;
			slot.LastPhysicsStateVersion = physicsVersion;

			var currentVersion = Volatile.Read(ref _outputVersion);
			if (!isFreshOrResetSlot && slot.OutputVersion == currentVersion) {
				coilCount = slot.CoilCount;
				lampCount = slot.LampCount;
				giCount = slot.GiCount;
				return;
			}

			lock (_lock) {
				var lockedOutputVersion = _outputVersion;

				if (slot.CoilVersion != _coilVersion) {
					var count = System.Math.Min(_activeCoilCount, coilCap);
					for (var i = 0; i < count; i++) {
						target.WriteCoil(i, _activeCoilIds[i], _activeCoilValues[i]);
					}
					slot.CoilVersion = _coilVersion;
					slot.CoilCount = count;
				}
				coilCount = slot.CoilCount;

				if (slot.LampVersion != _lampVersion) {
					var count = System.Math.Min(_activeLampCount, lampCap);
					for (var i = 0; i < count; i++) {
						target.WriteLamp(i, _activeLampIds[i], _activeLampValues[i]);
					}
					slot.LampVersion = _lampVersion;
					slot.LampCount = count;
				}
				lampCount = slot.LampCount;

				if (slot.GiVersion != _giVersion) {
					var count = System.Math.Min(_activeGiCount, giCap);
					for (var i = 0; i < count; i++) {
						target.WriteGi(i, _activeGiIds[i], _activeGiValues[i]);
					}
					slot.GiVersion = _giVersion;
					slot.GiCount = count;
				}
				giCount = slot.GiCount;

				slot.OutputVersion = lockedOutputVersion;
			}
		}

		private int FindOrAllocateSlot(IntPtr coilKey, int coilCap, IntPtr lampKey, int lampCap, IntPtr giKey, int giCap)
		{
			for (var i = 0; i < _slotCacheCount; i++) {
				if (_slotCaches[i].Matches(coilKey, coilCap, lampKey, lampCap, giKey, giCap)) {
					return i;
				}
			}

			int slotIndex;
			if (_slotCacheCount < SlotCacheCapacity) {
				slotIndex = _slotCacheCount++;
			} else {
				slotIndex = _nextSlotEvictionIndex++;
				if (_nextSlotEvictionIndex >= SlotCacheCapacity) {
					_nextSlotEvictionIndex = 0;
				}
			}

			_slotCaches[slotIndex] = new SlotCache {
				CoilKey = coilKey,
				CoilCapacity = coilCap,
				LampKey = lampKey,
				LampCapacity = lampCap,
				GiKey = giKey,
				GiCapacity = giCap,
			};
			return slotIndex;
		}

		private bool SetCoilLocked(int id, byte value)
		{
			int denseIndex;
			if ((uint)id < CoilTableSize) {
				denseIndex = _coilIndexById[id];
				if (denseIndex >= 0) {
					if (_activeCoilValues[denseIndex] == value) {
						return false;
					}
					_activeCoilValues[denseIndex] = value;
					return true;
				}
				EnsureCapacity(ref _activeCoilIds, ref _activeCoilValues, _activeCoilCount + 1);
				denseIndex = _activeCoilCount++;
				_activeCoilIds[denseIndex] = id;
				_activeCoilValues[denseIndex] = value;
				_coilIndexById[id] = denseIndex;
				return true;
			}

			_overflowCoilIndex ??= new Dictionary<int, int>();
			if (_overflowCoilIndex.TryGetValue(id, out denseIndex)) {
				if (_activeCoilValues[denseIndex] == value) {
					return false;
				}
				_activeCoilValues[denseIndex] = value;
				return true;
			}
			EnsureCapacity(ref _activeCoilIds, ref _activeCoilValues, _activeCoilCount + 1);
			denseIndex = _activeCoilCount++;
			_activeCoilIds[denseIndex] = id;
			_activeCoilValues[denseIndex] = value;
			_overflowCoilIndex[id] = denseIndex;
			return true;
		}

		private bool SetLampLocked(int id, float value)
		{
			int denseIndex;
			if ((uint)id < LampTableSize) {
				denseIndex = _lampIndexById[id];
				if (denseIndex >= 0) {
					if (_activeLampValues[denseIndex] == value) {
						return false;
					}
					_activeLampValues[denseIndex] = value;
					return true;
				}
				EnsureCapacity(ref _activeLampIds, ref _activeLampValues, _activeLampCount + 1);
				denseIndex = _activeLampCount++;
				_activeLampIds[denseIndex] = id;
				_activeLampValues[denseIndex] = value;
				_lampIndexById[id] = denseIndex;
				return true;
			}

			_overflowLampIndex ??= new Dictionary<int, int>();
			if (_overflowLampIndex.TryGetValue(id, out denseIndex)) {
				if (_activeLampValues[denseIndex] == value) {
					return false;
				}
				_activeLampValues[denseIndex] = value;
				return true;
			}
			EnsureCapacity(ref _activeLampIds, ref _activeLampValues, _activeLampCount + 1);
			denseIndex = _activeLampCount++;
			_activeLampIds[denseIndex] = id;
			_activeLampValues[denseIndex] = value;
			_overflowLampIndex[id] = denseIndex;
			return true;
		}

		private bool SetGiLocked(int id, float value)
		{
			int denseIndex;
			if ((uint)id < GiTableSize) {
				denseIndex = _giIndexById[id];
				if (denseIndex >= 0) {
					if (_activeGiValues[denseIndex] == value) {
						return false;
					}
					_activeGiValues[denseIndex] = value;
					return true;
				}
				EnsureCapacity(ref _activeGiIds, ref _activeGiValues, _activeGiCount + 1);
				denseIndex = _activeGiCount++;
				_activeGiIds[denseIndex] = id;
				_activeGiValues[denseIndex] = value;
				_giIndexById[id] = denseIndex;
				return true;
			}

			_overflowGiIndex ??= new Dictionary<int, int>();
			if (_overflowGiIndex.TryGetValue(id, out denseIndex)) {
				if (_activeGiValues[denseIndex] == value) {
					return false;
				}
				_activeGiValues[denseIndex] = value;
				return true;
			}
			EnsureCapacity(ref _activeGiIds, ref _activeGiValues, _activeGiCount + 1);
			denseIndex = _activeGiCount++;
			_activeGiIds[denseIndex] = id;
			_activeGiValues[denseIndex] = value;
			_overflowGiIndex[id] = denseIndex;
			return true;
		}

		private static void EnsureCapacity<TValue>(ref int[] ids, ref TValue[] values, int needed)
		{
			if (needed <= ids.Length) {
				return;
			}
			var newCapacity = ids.Length * 2;
			while (newCapacity < needed) {
				newCapacity *= 2;
			}
			Array.Resize(ref ids, newCapacity);
			Array.Resize(ref values, newCapacity);
		}

		private static void FillMinusOne(int[] array)
		{
			for (var i = 0; i < array.Length; i++) {
				array[i] = -1;
			}
		}
	}

	/// <summary>
	/// Flat-indexed PinMAME ID to VPE mapping ID lookup table (with overflow fallback for IDs
	/// outside the dense range), eliminating dictionary lookups on hot output paths.
	/// </summary>
	internal sealed class PinMameIndexedMappingTable
	{
		private readonly string[][] _flat;
		private Dictionary<int, string[]> _overflow;

		public PinMameIndexedMappingTable(int tableSize)
		{
			_flat = new string[tableSize][];
		}

		public void Rebuild(Dictionary<int, List<string>> source)
		{
			Array.Clear(_flat, 0, _flat.Length);
			_overflow?.Clear();
			if (source == null || source.Count == 0) {
				return;
			}

			foreach (var entry in source) {
				var array = entry.Value.ToArray();
				if ((uint)entry.Key < (uint)_flat.Length) {
					_flat[entry.Key] = array;
				} else {
					_overflow ??= new Dictionary<int, string[]>();
					_overflow[entry.Key] = array;
				}
			}
		}

		public bool TryGetMappings(int pinMameId, out string[] mappingIds)
		{
			if ((uint)pinMameId < (uint)_flat.Length) {
				mappingIds = _flat[pinMameId];
				return mappingIds != null;
			}
			if (_overflow != null && _overflow.TryGetValue(pinMameId, out mappingIds)) {
				return true;
			}
			mappingIds = null;
			return false;
		}
	}

	/// <summary>
	/// Flat-indexed last-applied float output tracker for <c>ApplySharedState</c>, eliminating
	/// per-entry dictionary lookups and cross-thread dictionary mutations.
	/// </summary>
	internal sealed class PinMameAppliedValueTable
	{
		private readonly float[] _values;
		private readonly bool[] _hasValue;
		private Dictionary<int, float> _overflow;

		public PinMameAppliedValueTable(int tableSize)
		{
			_values = new float[tableSize];
			_hasValue = new bool[tableSize];
		}

		/// <summary>
		/// Checks whether <paramref name="value"/> differs from the last applied value for
		/// <paramref name="pinMameId"/> and records it if so.
		/// </summary>
		public bool TryMarkChanged(int pinMameId, float value)
		{
			if ((uint)pinMameId < (uint)_values.Length) {
				if (_hasValue[pinMameId] && _values[pinMameId] == value) {
					return false;
				}
				_hasValue[pinMameId] = true;
				_values[pinMameId] = value;
				return true;
			}

			_overflow ??= new Dictionary<int, float>();
			if (_overflow.TryGetValue(pinMameId, out var current) && current == value) {
				return false;
			}
			_overflow[pinMameId] = value;
			return true;
		}

		public void Clear()
		{
			Array.Clear(_hasValue, 0, _hasValue.Length);
			_overflow?.Clear();
		}
	}
}
