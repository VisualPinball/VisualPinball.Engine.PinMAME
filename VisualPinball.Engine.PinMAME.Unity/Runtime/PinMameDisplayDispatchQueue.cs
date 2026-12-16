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
using System.Runtime.InteropServices;
using System.Threading;

namespace VisualPinball.Engine.PinMAME
{
	/// <summary>
	/// Display configuration announcement queued by PinMAME for delivery on the main thread
	/// strictly ahead of any frames belonging to <see cref="Generation"/>.
	/// </summary>
	internal readonly struct PinMameDisplayConfigEvent
	{
		public readonly int Index;
		public readonly string DisplayId;
		public readonly bool IsDmd;
		public readonly int Width;
		public readonly int Height;
		public readonly int ByteLength;
		public readonly int Generation;
		public readonly long Sequence;

		public PinMameDisplayConfigEvent(int index, string displayId, bool isDmd, int width, int height, int byteLength, int generation, long sequence)
		{
			Index = index;
			DisplayId = displayId;
			IsDmd = isDmd;
			Width = width;
			Height = height;
			ByteLength = byteLength;
			Generation = generation;
			Sequence = sequence;
		}
	}

	/// <summary>
	/// Preallocated per-display frame ring and sequenced config dispatcher bridging PinMAME's
	/// emulation thread and Unity's main thread without per-frame heap allocations.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <b>Buffer ownership contract:</b> Pooled <typeparamref name="TFrame"/> instances and their
	/// backing <see cref="byte"/> arrays are immutable for the duration of the <c>onFrame</c> callback
	/// executed inside <see cref="Drain"/> or <see cref="TryDrainOne"/>. Once the callback returns,
	/// the slot is returned to the pool and may be overwritten by a subsequent frame. Subscribers
	/// that retain pixel or segment data past the callback must copy the array.
	/// </para>
	/// <para>
	/// Configuration events and frame updates share a monotonic <see cref="PinMameDispatchSequence"/>
	/// and per-display generation counter, guaranteeing that display configuration, resize, and
	/// restart notifications always execute before frames belonging to that generation, and preserving
	/// capture ordering relative to sibling queues (such as coils) sharing the same sequence. Frame
	/// bursts past <see cref="DefaultPendingCapacity"/> (32 frames ≈ 530 ms at 60 Hz) evict only the
	/// oldest undelivered frame for that display; configuration events are never dropped and a slot
	/// checked out by the consumer callback is never overwritten.
	/// </para>
	/// </remarks>
	internal sealed class PinMameDisplayDispatchQueue<TFormat, TFrame>
	{
		public const int DefaultPendingCapacity = 32;
		private const int DenseChannelCapacity = 32;

		private sealed class DisplayGeneration
		{
			public readonly int Generation;
			public readonly string DisplayId;
			public readonly int ByteLength;
			public readonly FrameSlot[] FreeSlots;
			public int FreeCount;
			public bool Cleared;

			public DisplayGeneration(int generation, string displayId, int byteLength, int slotCount)
			{
				Generation = generation;
				DisplayId = displayId;
				ByteLength = byteLength;
				FreeSlots = new FrameSlot[slotCount];
				for (var i = 0; i < slotCount; i++) {
					FreeSlots[i] = new FrameSlot(this, byteLength);
				}
				FreeCount = slotCount;
			}

			public FrameSlot PopFreeSlot()
			{
				if (FreeCount <= 0) {
					return null;
				}
				var slot = FreeSlots[--FreeCount];
				FreeSlots[FreeCount] = null;
				return slot;
			}

			public void PushFreeSlot(FrameSlot slot)
			{
				if (Cleared || FreeCount >= FreeSlots.Length) {
					return;
				}
				FreeSlots[FreeCount++] = slot;
			}
		}

		private sealed class FrameSlot
		{
			public readonly DisplayGeneration OwnerGeneration;
			public readonly byte[] Bytes;
			public TFrame CachedFrame;
			public int CachedFormatKey;
			public bool HasCachedFrame;
			public long Sequence;

			public FrameSlot(DisplayGeneration ownerGeneration, int byteLength)
			{
				OwnerGeneration = ownerGeneration;
				Bytes = new byte[byteLength];
			}
		}

		private sealed class DisplayChannel
		{
			public readonly int Index;
			public readonly FrameSlot[] PendingRing;
			public int PendingHead;
			public int PendingTail;
			public int PendingCount;
			public int MaxPending;
			public int Generation;
			public DisplayGeneration CurrentGeneration;

			public DisplayChannel(int index, int pendingCapacity)
			{
				Index = index;
				PendingRing = new FrameSlot[pendingCapacity];
			}

			public long PeekPendingSequence()
			{
				return PendingRing[PendingHead].Sequence;
			}

			public void EnqueuePending(FrameSlot slot)
			{
				PendingRing[PendingTail] = slot;
				PendingTail++;
				if (PendingTail == PendingRing.Length) {
					PendingTail = 0;
				}
				PendingCount++;
			}

			public FrameSlot DequeuePending()
			{
				var slot = PendingRing[PendingHead];
				PendingRing[PendingHead] = null;
				PendingHead++;
				if (PendingHead == PendingRing.Length) {
					PendingHead = 0;
				}
				PendingCount--;
				return slot;
			}
		}

		private readonly object _lock = new();
		private readonly Func<string, TFormat, byte[], TFrame> _frameFactory;
		private readonly PinMameDispatchSequence _sequence;
		private readonly int _pendingCapacity;
		private readonly int _slotCount;

		private readonly DisplayChannel[] _denseChannels = new DisplayChannel[DenseChannelCapacity];
		private Dictionary<int, DisplayChannel> _overflowChannels;
		private readonly List<DisplayChannel> _activeChannels = new(8);
		private readonly Queue<PinMameDisplayConfigEvent> _pendingConfigs = new(8);

		private int _pendingTotalCount;
		private int _volatilePendingCount;
		private int _displayCount;

		public PinMameDisplayDispatchQueue(
			Func<string, TFormat, byte[], TFrame> frameFactory,
			int pendingCapacityPerDisplay = DefaultPendingCapacity,
			PinMameDispatchSequence sequence = null)
		{
			_frameFactory = frameFactory ?? throw new ArgumentNullException(nameof(frameFactory));
			if (pendingCapacityPerDisplay <= 0) {
				throw new ArgumentOutOfRangeException(nameof(pendingCapacityPerDisplay));
			}
			_sequence = sequence ?? new PinMameDispatchSequence();
			_pendingCapacity = pendingCapacityPerDisplay;
			// Pigeonhole bound: PendingCapacity queued + 1 consumer-checked-out + 1 producer-writing.
			_slotCount = pendingCapacityPerDisplay + 2;
		}

		public int DisplayCount => Volatile.Read(ref _displayCount);

		public long Configure(int index, string displayId, bool isDmd, int width, int height, int byteLength, int pendingCapacity = 0)
		{
			if (index < 0) {
				throw new ArgumentOutOfRangeException(nameof(index));
			}
			if (string.IsNullOrEmpty(displayId)) {
				throw new ArgumentException("Display ID must be non-empty.", nameof(displayId));
			}
			if (byteLength <= 0) {
				throw new ArgumentOutOfRangeException(nameof(byteLength));
			}
			if (pendingCapacity < 0 || pendingCapacity > _pendingCapacity) {
				throw new ArgumentOutOfRangeException(nameof(pendingCapacity));
			}

			lock (_lock) {
				var channel = GetOrCreateChannelLocked(index);
				var generationNumber = ++channel.Generation;
				channel.CurrentGeneration = new DisplayGeneration(generationNumber, displayId, byteLength, pendingCapacity > 0 ? pendingCapacity + 2 : _slotCount);
				channel.MaxPending = pendingCapacity > 0 ? pendingCapacity : _pendingCapacity;

				var sequence = _sequence.Next();
				_pendingConfigs.Enqueue(new PinMameDisplayConfigEvent(index, displayId, isDmd, width, height, byteLength, generationNumber, sequence));
				_pendingTotalCount++;
				Volatile.Write(ref _volatilePendingCount, _pendingTotalCount);
				return sequence;
			}
		}

		public bool TryEnqueueFrame(int index, TFormat format, int formatKey, IntPtr framePtr, int copyLength)
		{
			return TryEnqueueFrame(index, format, formatKey, framePtr, copyLength, out _);
		}

		public bool TryEnqueueFrame(int index, TFormat format, int formatKey, IntPtr framePtr, int copyLength, out bool droppedOldest)
		{
			droppedOldest = false;
			if (index < 0 || framePtr == IntPtr.Zero || copyLength < 0) {
				return false;
			}

			if (!TryCheckoutProducerSlot(index, out var channel, out var generation, out var slot)) {
				return false;
			}

			var published = false;
			try {
				var bytesToCopy = System.Math.Min(copyLength, slot.Bytes.Length);
				if (bytesToCopy > 0) {
					Marshal.Copy(framePtr, slot.Bytes, 0, bytesToCopy);
				}
				if (bytesToCopy < slot.Bytes.Length) {
					Array.Clear(slot.Bytes, bytesToCopy, slot.Bytes.Length - bytesToCopy);
				}

				published = PublishProducerSlot(channel, generation, slot, format, formatKey, out droppedOldest);
				return published;
			} finally {
				if (!published) {
					lock (_lock) {
						generation.PushFreeSlot(slot);
					}
				}
			}
		}

		public bool TryEnqueueFrame(int index, TFormat format, int formatKey, ReadOnlySpan<byte> frameBytes)
		{
			return TryEnqueueFrame(index, format, formatKey, frameBytes, out _);
		}

		public bool TryEnqueueFrame(int index, TFormat format, int formatKey, ReadOnlySpan<byte> frameBytes, out bool droppedOldest)
		{
			droppedOldest = false;
			if (index < 0) {
				return false;
			}

			if (!TryCheckoutProducerSlot(index, out var channel, out var generation, out var slot)) {
				return false;
			}

			var published = false;
			try {
				var bytesToCopy = System.Math.Min(frameBytes.Length, slot.Bytes.Length);
				if (bytesToCopy > 0) {
					frameBytes.Slice(0, bytesToCopy).CopyTo(slot.Bytes);
				}
				if (bytesToCopy < slot.Bytes.Length) {
					Array.Clear(slot.Bytes, bytesToCopy, slot.Bytes.Length - bytesToCopy);
				}

				published = PublishProducerSlot(channel, generation, slot, format, formatKey, out droppedOldest);
				return published;
			} finally {
				if (!published) {
					lock (_lock) {
						generation.PushFreeSlot(slot);
					}
				}
			}
		}

		public bool TryPeekNextSequence(long maxSequence, out long nextSequence)
		{
			if (Volatile.Read(ref _volatilePendingCount) == 0) {
				nextSequence = 0;
				return false;
			}

			lock (_lock) {
				var bestSequence = long.MaxValue;
				if (_pendingConfigs.Count > 0) {
					var configSeq = _pendingConfigs.Peek().Sequence;
					if (configSeq <= maxSequence && configSeq < bestSequence) {
						bestSequence = configSeq;
					}
				}

				for (var i = 0; i < _activeChannels.Count; i++) {
					var ch = _activeChannels[i];
					if (ch.PendingCount > 0) {
						var frameSeq = ch.PeekPendingSequence();
						if (frameSeq <= maxSequence && frameSeq < bestSequence) {
							bestSequence = frameSeq;
						}
					}
				}

				if (bestSequence == long.MaxValue) {
					nextSequence = 0;
					return false;
				}
				nextSequence = bestSequence;
				return true;
			}
		}

		public bool TryDrainOne(long maxSequence, Action<PinMameDisplayConfigEvent> onConfig, Action<TFrame> onFrame, Action<Exception> onError = null)
		{
			if (Volatile.Read(ref _volatilePendingCount) == 0) {
				return false;
			}

			var isConfig = false;
			PinMameDisplayConfigEvent configEvent = default;
			FrameSlot frameSlot = null;

			lock (_lock) {
				var bestSequence = long.MaxValue;
				var configWins = false;
				DisplayChannel winningChannel = null;

				if (_pendingConfigs.Count > 0) {
					var configSeq = _pendingConfigs.Peek().Sequence;
					if (configSeq <= maxSequence && configSeq < bestSequence) {
						bestSequence = configSeq;
						configWins = true;
					}
				}

				for (var i = 0; i < _activeChannels.Count; i++) {
					var ch = _activeChannels[i];
					if (ch.PendingCount > 0) {
						var frameSeq = ch.PeekPendingSequence();
						if (frameSeq <= maxSequence && frameSeq < bestSequence) {
							bestSequence = frameSeq;
							configWins = false;
							winningChannel = ch;
						}
					}
				}

				if (bestSequence == long.MaxValue) {
					return false;
				}

				if (configWins) {
					isConfig = true;
					configEvent = _pendingConfigs.Dequeue();
				} else {
					frameSlot = winningChannel.DequeuePending();
				}

				_pendingTotalCount--;
				Volatile.Write(ref _volatilePendingCount, _pendingTotalCount);
			}

			if (isConfig) {
				try {
					onConfig?.Invoke(configEvent);
				} catch (Exception e) {
					onError?.Invoke(e);
				}
			} else {
				try {
					onFrame?.Invoke(frameSlot.CachedFrame);
				} catch (Exception e) {
					onError?.Invoke(e);
				} finally {
					lock (_lock) {
						frameSlot.OwnerGeneration.PushFreeSlot(frameSlot);
					}
				}
			}

			return true;
		}

		public int Drain(Action<PinMameDisplayConfigEvent> onConfig, Action<TFrame> onFrame, Action<Exception> onError = null)
		{
			if (Volatile.Read(ref _volatilePendingCount) == 0) {
				return 0;
			}

			var maxSequence = _sequence.Current;
			var drained = 0;
			while (TryDrainOne(maxSequence, onConfig, onFrame, onError)) {
				drained++;
			}
			return drained;
		}

		public void Clear()
		{
			lock (_lock) {
				_pendingConfigs.Clear();
				for (var i = 0; i < _activeChannels.Count; i++) {
					var channel = _activeChannels[i];
					if (channel.CurrentGeneration != null) {
						channel.CurrentGeneration.Cleared = true;
						channel.CurrentGeneration = null;
					}
					while (channel.PendingCount > 0) {
						var slot = channel.DequeuePending();
						slot.OwnerGeneration.Cleared = true;
					}
					channel.PendingHead = 0;
					channel.PendingTail = 0;
				}
				_activeChannels.Clear();
				Array.Clear(_denseChannels, 0, _denseChannels.Length);
				_overflowChannels?.Clear();
				_pendingTotalCount = 0;
				Volatile.Write(ref _volatilePendingCount, 0);
				Volatile.Write(ref _displayCount, 0);
			}
		}

		private bool TryCheckoutProducerSlot(int index, out DisplayChannel channel, out DisplayGeneration generation, out FrameSlot slot)
		{
			lock (_lock) {
				channel = FindChannelLocked(index);
				if (channel == null || channel.CurrentGeneration == null) {
					generation = null;
					slot = null;
					return false;
				}

				generation = channel.CurrentGeneration;
				slot = generation.PopFreeSlot();
				if (slot == null) {
					// Defensive fallback if ever called reentrantly/concurrently from multiple producers.
					slot = new FrameSlot(generation, generation.ByteLength);
				}
				return true;
			}
		}

		private bool PublishProducerSlot(DisplayChannel channel, DisplayGeneration generation, FrameSlot slot, TFormat format, int formatKey, out bool droppedOldest)
		{
			droppedOldest = false;
			if (!slot.HasCachedFrame || slot.CachedFormatKey != formatKey) {
				slot.CachedFrame = _frameFactory(generation.DisplayId, format, slot.Bytes);
				slot.CachedFormatKey = formatKey;
				slot.HasCachedFrame = true;
			}

			lock (_lock) {
				if (generation.Cleared || !ReferenceEquals(channel.CurrentGeneration, generation)) {
					return false;
				}

				while (channel.PendingCount >= channel.MaxPending) {
					var evicted = channel.DequeuePending();
					_pendingTotalCount--;
					droppedOldest = true;
					if (!evicted.OwnerGeneration.Cleared && ReferenceEquals(evicted.OwnerGeneration, channel.CurrentGeneration)) {
						evicted.OwnerGeneration.PushFreeSlot(evicted);
					}
				}

				slot.Sequence = _sequence.Next();
				channel.EnqueuePending(slot);
				_pendingTotalCount++;
				Volatile.Write(ref _volatilePendingCount, _pendingTotalCount);
				return true;
			}
		}

		private DisplayChannel FindChannelLocked(int index)
		{
			if ((uint)index < DenseChannelCapacity) {
				return _denseChannels[index];
			}
			return _overflowChannels != null && _overflowChannels.TryGetValue(index, out var channel) ? channel : null;
		}

		private DisplayChannel GetOrCreateChannelLocked(int index)
		{
			var channel = FindChannelLocked(index);
			if (channel != null) {
				return channel;
			}

			channel = new DisplayChannel(index, _pendingCapacity) { MaxPending = _pendingCapacity };
			if ((uint)index < DenseChannelCapacity) {
				_denseChannels[index] = channel;
			} else {
				_overflowChannels ??= new Dictionary<int, DisplayChannel>();
				_overflowChannels[index] = channel;
			}
			_activeChannels.Add(channel);
			Volatile.Write(ref _displayCount, _activeChannels.Count);
			return channel;
		}
	}
}
