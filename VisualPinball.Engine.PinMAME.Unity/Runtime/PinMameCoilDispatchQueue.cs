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
	/// Shared monotonic sequence generator used to preserve exact capture order across
	/// main-thread display and coil dispatch queues (e.g., when media/plugin triggers depend on
	/// solenoid-before-DMD or DMD-before-solenoid ordering within the same frame).
	/// </summary>
	internal sealed class PinMameDispatchSequence
	{
		private long _next;

		public long Next() => Interlocked.Increment(ref _next);
		public long Current => Volatile.Read(ref _next);
	}

	/// <summary>
	/// Merges pending display and coil events in strict ascending <see cref="PinMameDispatchSequence"/>
	/// order up to a frame's captured ceiling, handling concurrent display eviction without ever
	/// reversing relative coil/display order.
	/// </summary>
	internal static class PinMameSequencedDispatcher
	{
		public static void Drain<TFormat, TFrame>(
			PinMameDispatchSequence sequence,
			PinMameDisplayDispatchQueue<TFormat, TFrame> displayQueue,
			PinMameCoilDispatchQueue coilQueue,
			Action<PinMameDisplayConfigEvent> onDisplayConfig,
			Action<TFrame> onDisplayFrame,
			Action<PendingCoilDispatch> onCoil,
			Action<Exception> onError = null)
		{
			if (sequence == null || (displayQueue == null && coilQueue == null)) {
				return;
			}

			var maxSequence = sequence.Current;
			while (true) {
				long displaySeq = 0;
				var hasDisplay = displayQueue != null && displayQueue.TryPeekNextSequence(maxSequence, out displaySeq);
				long coilSeq = 0;
				var hasCoil = coilQueue != null && coilQueue.TryPeekNextSequence(maxSequence, out coilSeq);
				if (!hasDisplay && !hasCoil) {
					break;
				}

				if (hasCoil && (!hasDisplay || coilSeq < displaySeq)) {
					var coilLimit = hasDisplay ? displaySeq - 1 : maxSequence;
					var drained = coilQueue.DrainUpTo(coilLimit, flushReconcile: true, onCoil, onError);
					if (drained == 0 && !hasDisplay) {
						break;
					}
				} else {
					// Bound display dequeue by the competing coil sequence so concurrent eviction
					// of the peeked display frame cannot pull a newer frame ahead of an older coil edge.
					var displayLimit = hasCoil ? coilSeq - 1 : maxSequence;
					if (!displayQueue.TryDrainOne(displayLimit, onDisplayConfig, onDisplayFrame, onError)) {
						if (!hasCoil) {
							break;
						}
					}
				}
			}
		}
	}

	/// <summary>
	/// Preallocated main-thread coil event payload queued from PinMAME's solenoid callback.
	/// Carries the entire preallocated mapping array for a PinMAME solenoid ID so multi-mapping
	/// aliases are always dispatched together atomically.
	/// </summary>
	internal readonly struct PendingCoilDispatch
	{
		public readonly int PinMameId;
		public readonly string[] CoilIds;
		public readonly float Intensity;
		public readonly long Sequence;

		public PendingCoilDispatch(int pinMameId, string[] coilIds, float intensity, long sequence)
		{
			PinMameId = pinMameId;
			CoilIds = coilIds;
			Intensity = intensity;
			Sequence = sequence;
		}
	}

	/// <summary>
	/// Bounded preallocated ring buffer for main-thread coil dispatch, eliminating per-solenoid
	/// closure and delegate allocations while preserving FIFO edge ordering, atomic multi-mapping
	/// fan-out, and overflow state reconciliation.
	/// </summary>
	/// <remarks>
	/// On overflow (e.g., if the main thread stalls for thousands of solenoid edges), the oldest
	/// queued entry is evicted and its solenoid ID is flagged for reconciliation. Whenever all
	/// queued edges up to a drain ceiling finish, any evicted solenoid whose latest state is
	/// eligible (sequence &lt;= ceiling) and was not already delivered by a surviving entry is
	/// re-emitted with its latest intensity across all mapped aliases so no device can be left stuck
	/// ON or with diverging alias states — even if new events keep arriving past the ceiling.
	/// </remarks>
	internal sealed class PinMameCoilDispatchQueue
	{
		public const int DefaultCapacity = 8192;
		private const int DenseCoilTableSize = PinMameSharedOutputState.CoilTableSize;

		private struct LatestCoilState
		{
			public string[] CoilIds;
			public float Intensity;
			public long Sequence;
			public bool NeedsReconcile;
			public bool InDirtyList;
		}

		private readonly object _lock = new();
		private readonly PinMameDispatchSequence _sequence;
		private readonly PendingCoilDispatch[] _ring;
		private PendingCoilDispatch[] _drainScratch;
		private readonly LatestCoilState[] _denseLatest = new LatestCoilState[DenseCoilTableSize];
		private readonly int[] _dirtyReconcileIds = new int[DenseCoilTableSize];
		private int _dirtyReconcileCount;
		private Dictionary<int, LatestCoilState> _overflowLatest;
		private List<int> _overflowReconcileIds;

		private int _head;
		private int _tail;
		private int _count;
		private int _activeReconcileCount;
		private int _volatilePendingWork;
		private bool _reconcilePending;

		public PinMameCoilDispatchQueue(int capacity = DefaultCapacity, PinMameDispatchSequence sequence = null)
		{
			if (capacity <= 0) {
				throw new ArgumentOutOfRangeException(nameof(capacity));
			}
			_sequence = sequence ?? new PinMameDispatchSequence();
			_ring = new PendingCoilDispatch[capacity];
			_drainScratch = new PendingCoilDispatch[capacity];
		}

		public int Capacity => _ring.Length;
		public int Count => Volatile.Read(ref _volatilePendingWork);

		public void Enqueue(int pinMameId, string[] coilIds, float intensity, out int countAfterEnqueue, out bool droppedOldest)
		{
			if (coilIds == null || coilIds.Length == 0) {
				countAfterEnqueue = Count;
				droppedOldest = false;
				return;
			}

			lock (_lock) {
				if (_count == _ring.Length) {
					var evicted = _ring[_head];
					_ring[_head] = default;
					_head++;
					if (_head == _ring.Length) {
						_head = 0;
					}
					_count--;
					MarkNeedsReconcileLocked(evicted.PinMameId);
					droppedOldest = true;
				} else {
					droppedOldest = false;
				}

				var seq = _sequence.Next();
				_ring[_tail] = new PendingCoilDispatch(pinMameId, coilIds, intensity, seq);
				_tail++;
				if (_tail == _ring.Length) {
					_tail = 0;
				}
				_count++;
				RecordLatestLocked(pinMameId, coilIds, intensity, seq);
				countAfterEnqueue = _count;
				Volatile.Write(ref _volatilePendingWork, _count + (_reconcilePending ? 1 : 0));
			}
		}

		public bool TryPeekNextSequence(long maxSequence, out long nextSequence)
		{
			if (Volatile.Read(ref _volatilePendingWork) == 0) {
				nextSequence = 0;
				return false;
			}

			lock (_lock) {
				var bestSequence = long.MaxValue;
				if (_count > 0) {
					var headSeq = _ring[_head].Sequence;
					if (headSeq <= maxSequence) {
						bestSequence = headSeq;
					}
				}

				if (_reconcilePending && TryGetEarliestEligibleReconcileSequenceLocked(maxSequence, out var reconcileSeq) && reconcileSeq < bestSequence) {
					bestSequence = reconcileSeq;
				}

				if (bestSequence != long.MaxValue) {
					nextSequence = bestSequence;
					return true;
				}

				nextSequence = 0;
				return false;
			}
		}

		public int Drain(Action<PendingCoilDispatch> onCoil, Action<Exception> onError = null)
		{
			return DrainUpTo(_sequence.Current, flushReconcile: true, onCoil, onError);
		}

		public int DrainUpTo(long maxSequence, bool flushReconcile, Action<PendingCoilDispatch> onCoil, Action<Exception> onError = null)
		{
			if (Volatile.Read(ref _volatilePendingWork) == 0) {
				return 0;
			}

			var drained = 0;
			var ringDrained = 0;
			lock (_lock) {
				while (_count > 0 && _ring[_head].Sequence <= maxSequence) {
					var entry = _ring[_head];
					_ring[_head] = default;
					_head++;
					if (_head == _ring.Length) {
						_head = 0;
					}
					_count--;
					if (_reconcilePending) {
						ClearReconcileIfLatestLocked(entry.PinMameId, entry.Sequence);
					}
					EnsureScratchCapacity(drained + 1);
					_drainScratch[drained++] = entry;
				}
				ringDrained = drained;

				// Reconcile any evicted solenoid whose latest state is <= maxSequence even when
				// newer events (> maxSequence) have already arrived in the ring. Also clear stale
				// dirty tracking immediately if all evicted solenoids were already satisfied above.
				if (_reconcilePending) {
					if (_activeReconcileCount == 0) {
						ClearSatisfiedDirtyListsLocked();
					} else if (flushReconcile) {
						AppendReconciledLocked(maxSequence, ref drained);
					}
				}

				Volatile.Write(ref _volatilePendingWork, _count + (_reconcilePending ? 1 : 0));
			}

			// Reconciled entries may carry sequences earlier than surviving ring entries (or unordered
			// relative to one another); restore exact capture sequence order before invoking callbacks.
			if (drained > ringDrained && drained > 1) {
				SortBySequence(_drainScratch, drained);
			}

			for (var i = 0; i < drained; i++) {
				try {
					onCoil?.Invoke(_drainScratch[i]);
				} catch (Exception e) {
					onError?.Invoke(e);
				}
			}

			if (drained > 0) {
				Array.Clear(_drainScratch, 0, drained);
			}
			return drained;
		}

		public void Clear()
		{
			lock (_lock) {
				Array.Clear(_ring, 0, _ring.Length);
				Array.Clear(_denseLatest, 0, _denseLatest.Length);
				_dirtyReconcileCount = 0;
				_overflowLatest?.Clear();
				_overflowReconcileIds?.Clear();
				_head = 0;
				_tail = 0;
				_count = 0;
				_activeReconcileCount = 0;
				_reconcilePending = false;
				Volatile.Write(ref _volatilePendingWork, 0);
			}
		}

		private void RecordLatestLocked(int pinMameId, string[] coilIds, float intensity, long sequence)
		{
			if ((uint)pinMameId < DenseCoilTableSize) {
				ref var latest = ref _denseLatest[pinMameId];
				latest.CoilIds = coilIds;
				latest.Intensity = intensity;
				latest.Sequence = sequence;
				return;
			}

			_overflowLatest ??= new Dictionary<int, LatestCoilState>();
			var state = _overflowLatest.TryGetValue(pinMameId, out var existing) ? existing : default;
			state.CoilIds = coilIds;
			state.Intensity = intensity;
			state.Sequence = sequence;
			_overflowLatest[pinMameId] = state;
		}

		private void MarkNeedsReconcileLocked(int pinMameId)
		{
			if ((uint)pinMameId < DenseCoilTableSize) {
				ref var latest = ref _denseLatest[pinMameId];
				if (!latest.NeedsReconcile) {
					latest.NeedsReconcile = true;
					_activeReconcileCount++;
				}
				_reconcilePending = true;
				if (!latest.InDirtyList) {
					latest.InDirtyList = true;
					_dirtyReconcileIds[_dirtyReconcileCount++] = pinMameId;
				}
				return;
			}

			if (_overflowLatest != null && _overflowLatest.TryGetValue(pinMameId, out var existing)) {
				if (!existing.NeedsReconcile) {
					existing.NeedsReconcile = true;
					_activeReconcileCount++;
				}
				_reconcilePending = true;
				if (!existing.InDirtyList) {
					existing.InDirtyList = true;
					_overflowReconcileIds ??= new List<int>();
					_overflowReconcileIds.Add(pinMameId);
				}
				_overflowLatest[pinMameId] = existing;
			}
		}

		private void ClearReconcileIfLatestLocked(int pinMameId, long dispatchedSequence)
		{
			if ((uint)pinMameId < DenseCoilTableSize) {
				ref var latest = ref _denseLatest[pinMameId];
				if (latest.NeedsReconcile && latest.Sequence == dispatchedSequence) {
					latest.NeedsReconcile = false;
					_activeReconcileCount--;
				}
				return;
			}

			if (_overflowLatest != null && _overflowLatest.TryGetValue(pinMameId, out var existing) && existing.NeedsReconcile && existing.Sequence == dispatchedSequence) {
				existing.NeedsReconcile = false;
				_activeReconcileCount--;
				_overflowLatest[pinMameId] = existing;
			}
		}

		private void ClearSatisfiedDirtyListsLocked()
		{
			for (var i = 0; i < _dirtyReconcileCount; i++) {
				_denseLatest[_dirtyReconcileIds[i]].InDirtyList = false;
			}
			_dirtyReconcileCount = 0;

			if (_overflowReconcileIds != null && _overflowReconcileIds.Count > 0) {
				if (_overflowLatest != null) {
					for (var i = 0; i < _overflowReconcileIds.Count; i++) {
						var id = _overflowReconcileIds[i];
						if (_overflowLatest.TryGetValue(id, out var existing)) {
							existing.InDirtyList = false;
							_overflowLatest[id] = existing;
						}
					}
				}
				_overflowReconcileIds.Clear();
			}

			_reconcilePending = false;
		}

		private bool TryGetEarliestEligibleReconcileSequenceLocked(long maxSequence, out long earliestSequence)
		{
			var best = long.MaxValue;
			for (var i = 0; i < _dirtyReconcileCount; i++) {
				ref var latest = ref _denseLatest[_dirtyReconcileIds[i]];
				if (latest.NeedsReconcile && latest.Sequence <= maxSequence && latest.Sequence < best) {
					best = latest.Sequence;
				}
			}

			if (_overflowReconcileIds != null && _overflowLatest != null) {
				for (var i = 0; i < _overflowReconcileIds.Count; i++) {
					if (_overflowLatest.TryGetValue(_overflowReconcileIds[i], out var latest) && latest.NeedsReconcile && latest.Sequence <= maxSequence && latest.Sequence < best) {
						best = latest.Sequence;
					}
				}
			}

			if (best != long.MaxValue) {
				earliestSequence = best;
				return true;
			}

			earliestSequence = 0;
			return false;
		}

		private void AppendReconciledLocked(long maxSequence, ref int drained)
		{
			var remainingDense = 0;
			for (var i = 0; i < _dirtyReconcileCount; i++) {
				var id = _dirtyReconcileIds[i];
				ref var latest = ref _denseLatest[id];
				if (!latest.NeedsReconcile) {
					latest.InDirtyList = false;
					continue;
				}
				if (latest.Sequence > maxSequence) {
					_dirtyReconcileIds[remainingDense++] = id;
					continue;
				}

				latest.NeedsReconcile = false;
				latest.InDirtyList = false;
				_activeReconcileCount--;
				if (latest.CoilIds != null && latest.CoilIds.Length > 0) {
					EnsureScratchCapacity(drained + 1);
					_drainScratch[drained++] = new PendingCoilDispatch(id, latest.CoilIds, latest.Intensity, latest.Sequence);
				}
			}
			_dirtyReconcileCount = remainingDense;

			var remainingOverflow = 0;
			if (_overflowReconcileIds != null && _overflowReconcileIds.Count > 0) {
				for (var i = 0; i < _overflowReconcileIds.Count; i++) {
					var id = _overflowReconcileIds[i];
					if (_overflowLatest == null || !_overflowLatest.TryGetValue(id, out var latest) || !latest.NeedsReconcile) {
						if (_overflowLatest != null && _overflowLatest.TryGetValue(id, out var cleaned)) {
							cleaned.InDirtyList = false;
							_overflowLatest[id] = cleaned;
						}
						continue;
					}
					if (latest.Sequence > maxSequence) {
						_overflowReconcileIds[remainingOverflow++] = id;
						continue;
					}

					latest.NeedsReconcile = false;
					latest.InDirtyList = false;
					_activeReconcileCount--;
					_overflowLatest[id] = latest;
					if (latest.CoilIds != null && latest.CoilIds.Length > 0) {
						EnsureScratchCapacity(drained + 1);
						_drainScratch[drained++] = new PendingCoilDispatch(id, latest.CoilIds, latest.Intensity, latest.Sequence);
					}
				}
				if (remainingOverflow < _overflowReconcileIds.Count) {
					_overflowReconcileIds.RemoveRange(remainingOverflow, _overflowReconcileIds.Count - remainingOverflow);
				}
			}

			_reconcilePending = _dirtyReconcileCount > 0 || remainingOverflow > 0;
		}

		private void EnsureScratchCapacity(int needed)
		{
			if (needed <= _drainScratch.Length) {
				return;
			}
			var newCapacity = _drainScratch.Length * 2;
			while (newCapacity < needed) {
				newCapacity *= 2;
			}
			Array.Resize(ref _drainScratch, newCapacity);
		}

		private static void SortBySequence(PendingCoilDispatch[] items, int count)
		{
			// In-place iterative heapsort: O(n log n) worst-case with zero allocations
			// on both CoreCLR and Unity Mono (unlike Array.Sort which allocates Comparison<T> on Mono).
			for (var start = (count / 2) - 1; start >= 0; start--) {
				SiftDown(items, start, count);
			}
			for (var end = count - 1; end > 0; end--) {
				var tmp = items[0];
				items[0] = items[end];
				items[end] = tmp;
				SiftDown(items, 0, end);
			}
		}

		private static void SiftDown(PendingCoilDispatch[] items, int root, int count)
		{
			while (true) {
				var left = (root << 1) + 1;
				if (left >= count) {
					return;
				}
				var largest = left;
				var right = left + 1;
				if (right < count && items[right].Sequence > items[left].Sequence) {
					largest = right;
				}
				if (items[largest].Sequence <= items[root].Sequence) {
					return;
				}
				var tmp = items[root];
				items[root] = items[largest];
				items[largest] = tmp;
				root = largest;
			}
		}
	}
}
