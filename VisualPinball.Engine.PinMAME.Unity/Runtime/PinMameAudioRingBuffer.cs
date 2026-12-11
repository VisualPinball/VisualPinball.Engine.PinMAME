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
using System.Threading;

namespace VisualPinball.Engine.PinMAME
{
	/// <summary>
	/// Lock-free single-producer, single-consumer (SPSC) ring buffer bridging PinMAME's audio
	/// callback thread (producer) and Unity's audio filter thread (consumer).
	/// </summary>
	/// <remarks>
	/// <para>
	/// Cursor ownership is strictly partitioned: only the producer updates <c>WritePos</c> and
	/// <c>DropToPos</c>, publishing both atomically in a single 64-bit word (<c>PublishedCursors</c>,
	/// 42-bit write frame index + 22-bit drop offset in frames) so reads and flushes are 100%
	/// wait-free and never spin or block Unity's audio thread; only the consumer writes
	/// <c>ReadPos</c>. Consumer-side flushes (such as plugin audio takeover) advance <c>ReadPos</c>
	/// to the observed <c>WritePos</c>. Producer-side latency overflow commits the new <c>WritePos</c>
	/// and <c>DropToPos</c> in one atomic exchange so the consumer never observes both a discarded
	/// backlog and its replacement, finishing any active partial block tail before jumping to the
	/// replacement. If a prolonged consumer stall fills the entire physical ring, the newest
	/// converted block is handed off via an atomic single-slot exchange carrying its exact
	/// <c>DiscardUpToWritePos</c> watermark, backed by a 3-slot preallocated pool with 4 recycle
	/// bins so repeated stall-and-recovery cycles never lose a slot or allocate bytes, and the
	/// consumer immediately resumes with fresh PCM in strict order. Format, sample-rate, and
	/// channel-count transitions swap in a fresh immutable ring descriptor via volatile reference
	/// publication so in-flight consumer reads never race with reconfigured buffers.
	/// </para>
	/// </remarks>
	internal sealed class PinMameAudioRingBuffer
	{
		public const int DefaultMaxQueuedFrames = 10;
		private const int MinCapacityFrames = 24;
		private const int RecycleBinCount = 4;
		private const int MaxReadLoopIterations = 4;
		// Pack (42-bit unsigned write frame count, 22-bit frame distance to DropToPos) into one
		// atomic 64-bit word: 42 bits = >2.9 years at 48 kHz (and Write() rotates to a fresh ring
		// before ever wrapping); 22 bits = 4,194,303 frames (>87 s at 48 kHz), far exceeding ring
		// capacity so any clamped offset satisfies DropToPos <= WritePos - Capacity <= ReadPos.
		private const int DropOffsetBits = 22;
		private const long MaxDropOffsetFrames = (1L << DropOffsetBits) - 1;
		private const ulong DropOffsetMask = (ulong)MaxDropOffsetFrames;
		private const long MaxWriteFrames = (1L << (64 - DropOffsetBits)) - 1;

		private sealed class OverflowSlot
		{
			public readonly float[] Buffer;
			public int Length;
			public long DiscardUpToWritePos;

			public OverflowSlot(int capacity)
			{
				Buffer = new float[capacity];
			}
		}

		private sealed class ChannelRing
		{
			public readonly int InputChannels;
			public readonly int OutputChannels;
			public readonly double SampleRate;
			public readonly int SamplesPerFrame;
			public readonly int FrameUnitSamples;
			public readonly int MaxQueuedSamples;
			public readonly int Capacity;
			public readonly int CapacityFrames;
			public readonly float[] Buffer;
			// One byte per ring frame (indexed by framePos % CapacityFrames): 1 marks the last
			// frame of a written block, 0 marks an interior frame. Sized to the full PCM ring
			// so block-boundary tracking can never saturate regardless of write size.
			public readonly byte[] BlockEndFlags;

			// Single atomic 64-bit publication of (WritePos, DropToPos) — wait-free for both threads.
			public long PublishedCursors;
			// Producer-only exact 64-bit cursors (always multiples of OutputChannels).
			public long WritePos;
			public long DropToPos;
			public long ProducerDropFloor;

			// Consumer-owned cursor (always a multiple of OutputChannels, monotonically non-decreasing).
			public long ReadPos;
			// Consumer-only flag indicating ReadPos sits at an exact block boundary (true initially at 0).
			public bool ConsumerAtBlockBoundary;

			// Atomic 3-slot overflow handoff pool used only when the physical ring has no
			// non-overlapping space left: 3 total slots vs 4 recycle bins guarantees no slot is ever lost.
			public OverflowSlot PendingOverflowSlot;
			public readonly OverflowSlot[] RecycledSlots = new OverflowSlot[RecycleBinCount];
			public OverflowSlot ProducerSpare0; // Producer thread only.
			public OverflowSlot ProducerSpare1; // Producer thread only.
			public OverflowSlot ConsumerOverflowTail; // Consumer thread only.
			public int ConsumerOverflowOffset; // Consumer thread only.

			public ChannelRing(int inputChannels, int outputChannels, double sampleRate, int samplesPerFrame, int maxQueuedSamples, int capacity, int overflowSlotCapacity)
			{
				InputChannels = inputChannels;
				OutputChannels = outputChannels;
				SampleRate = sampleRate;
				SamplesPerFrame = samplesPerFrame;
				FrameUnitSamples = System.Math.Max(1, samplesPerFrame * outputChannels);
				MaxQueuedSamples = maxQueuedSamples;
				Capacity = capacity;
				CapacityFrames = capacity / outputChannels;
				Buffer = new float[capacity];
				BlockEndFlags = new byte[CapacityFrames];
				ConsumerAtBlockBoundary = true;
				ProducerSpare0 = new OverflowSlot(overflowSlotCapacity);
				ProducerSpare1 = new OverflowSlot(overflowSlotCapacity);
				RecycledSlots[0] = new OverflowSlot(overflowSlotCapacity);
			}
		}

		private readonly int _maxQueuedFrames;
		private ChannelRing _activeRing;
		private ChannelRing _producerRing;
		private int _consumerChannels;

		public PinMameAudioRingBuffer(int maxQueuedFrames = DefaultMaxQueuedFrames)
		{
			if (maxQueuedFrames <= 0) {
				throw new ArgumentOutOfRangeException(nameof(maxQueuedFrames));
			}
			_maxQueuedFrames = maxQueuedFrames;
		}

		public int ConsumerChannels => Volatile.Read(ref _consumerChannels);

		/// <summary>
		/// Records the consumer's output channel count. Returns <c>true</c> when the channel count
		/// changes (including initial discovery), flushing any previously buffered audio before
		/// publishing the new channel count so a newly installed ring is never flushed.
		/// </summary>
		public bool SetConsumerChannels(int channels)
		{
			if (channels <= 0) {
				return false;
			}
			if (Volatile.Read(ref _consumerChannels) == channels) {
				return false;
			}
			FlushConsumer();
			Volatile.Write(ref _consumerChannels, channels);
			return true;
		}

		/// <summary>
		/// Called on the producer thread when PinMAME announces or changes the audio stream format.
		/// Discards any previously buffered audio and preallocates a matching ring when the consumer
		/// channel count is already known.
		/// </summary>
		public void ConfigureProducer(int inputChannels, double sampleRate, int samplesPerFrame)
		{
			_producerRing = null;
			Volatile.Write(ref _activeRing, null);

			if (inputChannels <= 0 || samplesPerFrame <= 0) {
				return;
			}

			var outChannels = Volatile.Read(ref _consumerChannels);
			if (outChannels <= 0) {
				return;
			}

			var ring = CreateRing(inputChannels, outChannels, sampleRate, samplesPerFrame, samplesPerFrame);
			_producerRing = ring;
			Volatile.Write(ref _activeRing, ring);
		}

		/// <summary>
		/// Discards buffered audio from any thread (e.g., on game end or destroy).
		/// </summary>
		public void Reset()
		{
			Volatile.Write(ref _activeRing, null);
		}

		/// <summary>
		/// Discards all currently queued samples from the consumer thread without touching producer cursors.
		/// </summary>
		public void FlushConsumer()
		{
			var ring = Volatile.Read(ref _activeRing);
			if (ring == null) {
				return;
			}
			if (ring.ConsumerOverflowTail != null) {
				RecycleSlot(ring, ring.ConsumerOverflowTail);
				ring.ConsumerOverflowTail = null;
				ring.ConsumerOverflowOffset = 0;
			}
			var pendingOverflow = Interlocked.Exchange(ref ring.PendingOverflowSlot, null);
			if (pendingOverflow != null) {
				RecycleSlot(ring, pendingOverflow);
			}
			ReadPublishedCursors(ring, out var writePos, out _);
			ring.ConsumerAtBlockBoundary = true;
			Interlocked.Exchange(ref ring.ReadPos, writePos);
		}

		/// <summary>
		/// Converts and writes interleaved float PCM frames from a managed span into the ring buffer.
		/// Producer thread only.
		/// </summary>
		public unsafe bool Write(ReadOnlySpan<float> src, int frameCount, int inputChannels, double sampleRate, int samplesPerFrame, float previousGain, float targetGain, out int droppedFrames)
		{
			if (frameCount <= 0 || inputChannels <= 0 || src.Length < checked(frameCount * inputChannels)) {
				droppedFrames = 0;
				return false;
			}
			fixed (float* ptr = src) {
				return Write(ptr, frameCount, inputChannels, sampleRate, samplesPerFrame, previousGain, targetGain, out droppedFrames);
			}
		}

		/// <summary>
		/// Converts and writes interleaved float PCM frames from a native pointer into the ring buffer
		/// with optional linear gain ramping across the block. Producer thread only.
		/// </summary>
		public unsafe bool Write(float* src, int frameCount, int inputChannels, double sampleRate, int samplesPerFrame, float previousGain, float targetGain, out int droppedFrames)
		{
			droppedFrames = 0;
			if (src == null || frameCount <= 0 || inputChannels <= 0) {
				return false;
			}

			var outChannels = Volatile.Read(ref _consumerChannels);
			if (outChannels <= 0) {
				return false;
			}

			var baseSamplesPerFrame = samplesPerFrame > 0 ? samplesPerFrame : frameCount;
			var incoming = checked(frameCount * outChannels);
			var ring = _producerRing;
			if (ring == null
			    || !ReferenceEquals(Volatile.Read(ref _activeRing), ring)
			    || ring.InputChannels != inputChannels
			    || ring.OutputChannels != outChannels
			    || ring.SampleRate != sampleRate
			    || ring.SamplesPerFrame != baseSamplesPerFrame
			    || ring.Capacity < incoming
			    || (ring.WritePos + incoming) / outChannels > MaxWriteFrames) {
				ring = CreateRing(inputChannels, outChannels, sampleRate, baseSamplesPerFrame, frameCount);
				_producerRing = ring;
				Volatile.Write(ref _activeRing, ring);
			}

			var writePos = ring.WritePos;
			var readPos = Interlocked.Read(ref ring.ReadPos);
			var floor = readPos > ring.ProducerDropFloor ? readPos : ring.ProducerDropFloor;
			var effectiveBuffered = writePos - floor;
			var physicalFree = ring.Capacity - (writePos - readPos);
			var frameUnit = ring.FrameUnitSamples;

			if (physicalFree < incoming) {
				// Consumer is stalled and the physical ring has no non-overlapping space left.
				// Stage the newest converted block in the atomic overflow slot carrying its exact
				// DiscardUpToWritePos watermark before committing DropToPos.
				var slot = ProducerAcquireSlot(ring, incoming);
				WriteConvertedSamples(src, frameCount, inputChannels, slot.Buffer, 0, incoming, outChannels, previousGain, targetGain);
				slot.Length = incoming;
				slot.DiscardUpToWritePos = writePos;

				var previousUnclaimed = Interlocked.Exchange(ref ring.PendingOverflowSlot, slot);
				var droppedOverflowSamples = 0L;
				if (previousUnclaimed != null) {
					droppedOverflowSamples = previousUnclaimed.Length;
					ProducerReturnSpare(ring, previousUnclaimed);
				}

				if (writePos > ring.ProducerDropFloor) {
					PublishCursors(ring, writePos, writePos);
					ring.ProducerDropFloor = writePos;
				}

				droppedFrames = (int)System.Math.Max(1, (effectiveBuffered + droppedOverflowSamples + frameUnit - 1) / frameUnit);
				return true;
			}

			var writeOffset = (int)(writePos % ring.Capacity);
			WriteConvertedSamples(src, frameCount, inputChannels, ring.Buffer, writeOffset, ring.Capacity, outChannels, previousGain, targetGain);
			MarkBlockEnd(ring, writePos / outChannels, frameCount);

			var newWritePos = writePos + incoming;
			if (effectiveBuffered >= ring.MaxQueuedSamples) {
				// Invalidate any older unclaimed physical-overflow slot superseded by this logical drop.
				var staleOverflow = Interlocked.Exchange(ref ring.PendingOverflowSlot, null);
				var droppedOverflowSamples = 0L;
				if (staleOverflow != null) {
					droppedOverflowSamples = staleOverflow.Length;
					ProducerReturnSpare(ring, staleOverflow);
				}

				// Publish newWritePos and DropToPos atomically so the consumer observes either
				// the old backlog OR the replacement block, never both.
				PublishCursors(ring, newWritePos, writePos);
				ring.ProducerDropFloor = writePos;
				droppedFrames = (int)System.Math.Max(1, (effectiveBuffered + droppedOverflowSamples + frameUnit - 1) / frameUnit);
			} else {
				PublishCursors(ring, newWritePos, ring.DropToPos);
			}

			return true;
		}

		/// <summary>
		/// Reads up to <paramref name="destination"/>.Length interleaved samples into
		/// <paramref name="destination"/>, zeroing any unread tail. Consumer thread only.
		/// </summary>
		/// <returns>The number of float samples copied from the ring buffer.</returns>
		public int Read(float[] destination, int channels)
		{
			if (destination == null || destination.Length == 0 || channels <= 0) {
				return 0;
			}

			var ring = Volatile.Read(ref _activeRing);
			if (ring == null || ring.OutputChannels != channels) {
				Array.Clear(destination, 0, destination.Length);
				return 0;
			}

			var alignedDestLength = (destination.Length / channels) * channels;
			if (alignedDestLength <= 0) {
				Array.Clear(destination, 0, destination.Length);
				return 0;
			}

			var writtenToDest = 0;
			var readPos = ring.ReadPos;

			// 1. Drain any leftover tail from a previous physical-overflow handoff slot.
			if (ring.ConsumerOverflowTail != null) {
				writtenToDest = CopyFromOverflowSlot(ring, ring.ConsumerOverflowTail, destination, writtenToDest, alignedDestLength);
				// If finishing the overflow tail filled destination, still advance ReadPos past any
				// already-discarded ring samples so physical ring capacity frees immediately.
				if (ring.ConsumerOverflowTail == null
				    && writtenToDest >= alignedDestLength
				    && ring.ConsumerAtBlockBoundary) {
					ReadPublishedCursors(ring, out var tailWritePos, out var tailDropTo);
					if (tailDropTo > readPos) {
						readPos = tailDropTo < tailWritePos ? tailDropTo : tailWritePos;
						ring.ConsumerAtBlockBoundary = true;
						Interlocked.Exchange(ref ring.ReadPos, readPos);
					}
				}
			}

			// 2. Bounded unified snapshot-and-consume loop: every WritePos snapshot used to copy ring
			// samples has PendingOverflowSlot confirmed null AFTER acquiring that snapshot, every
			// discard jump finishes any active partial ring block tail first, and total iterations
			// per audio callback are strictly bounded so Read() is wait-free.
			for (var iteration = 0; iteration < MaxReadLoopIterations && writtenToDest < alignedDestLength && ring.ConsumerOverflowTail == null; iteration++) {
				ReadPublishedCursors(ring, out var writePos, out var dropTo);
				var hasPendingOverflow = Volatile.Read(ref ring.PendingOverflowSlot) != null;

				// Before jumping past discarded samples (from either logical overflow or a pending
				// physical-overflow slot), finish the remaining tail of any partially read block.
				if ((dropTo > readPos || hasPendingOverflow) && !ring.ConsumerAtBlockBoundary) {
					var tailTarget = hasPendingOverflow ? writePos : dropTo;
					if (!FinishActivePartialBlockTail(ring, ref readPos, tailTarget, writePos, destination, ref writtenToDest, alignedDestLength)) {
						break;
					}
					continue;
				}

				if (hasPendingOverflow) {
					var overflow = Interlocked.Exchange(ref ring.PendingOverflowSlot, null);
					if (overflow != null) {
						ReadPublishedCursors(ring, out writePos, out dropTo);
						if (overflow.DiscardUpToWritePos < dropTo) {
							// A newer logical overflow superseded this physical-overflow slot.
							RecycleSlot(ring, overflow);
							if (dropTo > readPos) {
								readPos = dropTo < writePos ? dropTo : writePos;
								ring.ConsumerAtBlockBoundary = true;
								Interlocked.Exchange(ref ring.ReadPos, readPos);
							}
							continue;
						}

						var targetReadPos = overflow.DiscardUpToWritePos > dropTo ? overflow.DiscardUpToWritePos : dropTo;
						if (targetReadPos > readPos) {
							readPos = targetReadPos < writePos ? targetReadPos : writePos;
							ring.ConsumerAtBlockBoundary = true;
							Interlocked.Exchange(ref ring.ReadPos, readPos);
						}

						ring.ConsumerOverflowOffset = 0;
						writtenToDest = CopyFromOverflowSlot(ring, overflow, destination, writtenToDest, alignedDestLength);
						continue;
					}
				}

				if (dropTo > readPos) {
					readPos = dropTo < writePos ? dropTo : writePos;
					ring.ConsumerAtBlockBoundary = true;
					Interlocked.Exchange(ref ring.ReadPos, readPos);
				}

				var available = writePos - readPos;
				if (available <= 0) {
					break;
				}

				var remainingDest = alignedDestLength - writtenToDest;
				var toRead = available < remainingDest ? (int)available : remainingDest;
				CopyFromRing(ring, readPos, destination, writtenToDest, toRead);
				writtenToDest += toRead;
				readPos += toRead;
				var lastReadFrame = (readPos / ring.OutputChannels) - 1;
				ring.ConsumerAtBlockBoundary = ring.BlockEndFlags[lastReadFrame % ring.CapacityFrames] != 0;
				Interlocked.Exchange(ref ring.ReadPos, readPos);
				break;
			}

			if (writtenToDest < destination.Length) {
				Array.Clear(destination, writtenToDest, destination.Length - writtenToDest);
			}

			return writtenToDest;
		}

		private static void PublishCursors(ChannelRing ring, long writePos, long dropToPos)
		{
			ring.WritePos = writePos;
			ring.DropToPos = dropToPos;
			var writeFrames = (ulong)(writePos / ring.OutputChannels);
			var dropFrames = (ulong)(dropToPos / ring.OutputChannels);
			var offsetFrames = writeFrames >= dropFrames ? writeFrames - dropFrames : 0UL;
			if (offsetFrames > DropOffsetMask) {
				offsetFrames = DropOffsetMask;
			}
			var packed = unchecked((long)((writeFrames << DropOffsetBits) | offsetFrames));
			Interlocked.Exchange(ref ring.PublishedCursors, packed);
		}

		private static void ReadPublishedCursors(ChannelRing ring, out long writePos, out long dropToPos)
		{
			var packed = unchecked((ulong)Interlocked.Read(ref ring.PublishedCursors));
			var writeFrames = (long)(packed >> DropOffsetBits);
			var offsetFrames = (long)(packed & DropOffsetMask);
			writePos = writeFrames * ring.OutputChannels;
			dropToPos = (writeFrames - offsetFrames) * ring.OutputChannels;
		}

		private static void MarkBlockEnd(ChannelRing ring, long startFrame, int frameCount)
		{
			var capacityFrames = ring.CapacityFrames;
			var offset = (int)(startFrame % capacityFrames);
			if (frameCount > 1) {
				var clearCount = frameCount - 1;
				var firstClear = System.Math.Min(clearCount, capacityFrames - offset);
				Array.Clear(ring.BlockEndFlags, offset, firstClear);
				var secondClear = clearCount - firstClear;
				if (secondClear > 0) {
					Array.Clear(ring.BlockEndFlags, 0, secondClear);
				}
			}

			var endOffset = (offset + frameCount - 1) % capacityFrames;
			ring.BlockEndFlags[endOffset] = 1;
		}

		private static bool FinishActivePartialBlockTail(
			ChannelRing ring,
			ref long readPos,
			long discardBound,
			long writePos,
			float[] destination,
			ref int writtenToDest,
			int alignedDestLength)
		{
			var maxEnd = discardBound < writePos ? discardBound : writePos;
			if (maxEnd <= readPos) {
				ring.ConsumerAtBlockBoundary = true;
				return true;
			}

			var outChannels = ring.OutputChannels;
			var startFrame = readPos / outChannels;
			var maxEndFrame = maxEnd / outChannels;
			var capacityFrames = ring.CapacityFrames;
			var flags = ring.BlockEndFlags;

			// Scan forward through unread frames to locate the end of the active partial block.
			// All frames in [startFrame, maxEndFrame) are immutable until ReadPos advances.
			var offset = (int)(startFrame % capacityFrames);
			var framesToScan = (int)(maxEndFrame - startFrame);
			var tailFrames = framesToScan;
			for (var i = 0; i < framesToScan; i++) {
				if (flags[offset] != 0) {
					tailFrames = i + 1;
					break;
				}
				offset++;
				if (offset == capacityFrames) {
					offset = 0;
				}
			}

			var tailEnd = (startFrame + tailFrames) * outChannels;
			var tailRemaining = (int)(tailEnd - readPos);
			if (tailRemaining <= 0) {
				ring.ConsumerAtBlockBoundary = true;
				return true;
			}

			var copyTail = System.Math.Min(tailRemaining, alignedDestLength - writtenToDest);
			if (copyTail > 0) {
				CopyFromRing(ring, readPos, destination, writtenToDest, copyTail);
				writtenToDest += copyTail;
				readPos += copyTail;
				ring.ConsumerAtBlockBoundary = readPos >= tailEnd;
				Interlocked.Exchange(ref ring.ReadPos, readPos);
			}
			return ring.ConsumerAtBlockBoundary;
		}

		private static void CopyFromRing(ChannelRing ring, long readPos, float[] destination, int destOffset, int count)
		{
			var readOffset = (int)(readPos % ring.Capacity);
			var firstPart = System.Math.Min(count, ring.Capacity - readOffset);
			Array.Copy(ring.Buffer, readOffset, destination, destOffset, firstPart);
			var secondPart = count - firstPart;
			if (secondPart > 0) {
				Array.Copy(ring.Buffer, 0, destination, destOffset + firstPart, secondPart);
			}
		}

		private static OverflowSlot ProducerAcquireSlot(ChannelRing ring, int incoming)
		{
			if (ring.ProducerSpare0 != null) {
				var slot = ring.ProducerSpare0;
				ring.ProducerSpare0 = null;
				if (slot.Buffer.Length >= incoming) {
					return slot;
				}
			}
			if (ring.ProducerSpare1 != null) {
				var slot = ring.ProducerSpare1;
				ring.ProducerSpare1 = null;
				if (slot.Buffer.Length >= incoming) {
					return slot;
				}
			}

			var bins = ring.RecycledSlots;
			for (var i = 0; i < bins.Length; i++) {
				var recycled = Interlocked.Exchange(ref bins[i], null);
				if (recycled != null && recycled.Buffer.Length >= incoming) {
					return recycled;
				}
			}

			return new OverflowSlot(incoming);
		}

		private static void ProducerReturnSpare(ChannelRing ring, OverflowSlot slot)
		{
			if (ring.ProducerSpare0 == null) {
				ring.ProducerSpare0 = slot;
			} else if (ring.ProducerSpare1 == null) {
				ring.ProducerSpare1 = slot;
			} else {
				RecycleSlot(ring, slot);
			}
		}

		private static void RecycleSlot(ChannelRing ring, OverflowSlot slot)
		{
			var bins = ring.RecycledSlots;
			for (var i = 0; i < bins.Length; i++) {
				if (Interlocked.CompareExchange(ref bins[i], slot, null) == null) {
					return;
				}
			}
			Interlocked.Exchange(ref bins[0], slot);
		}

		private static int CopyFromOverflowSlot(ChannelRing ring, OverflowSlot slot, float[] destination, int destOffset, int alignedDestLength)
		{
			var available = slot.Length - ring.ConsumerOverflowOffset;
			var remainingDest = alignedDestLength - destOffset;
			var toCopy = available < remainingDest ? available : remainingDest;
			if (toCopy > 0) {
				Array.Copy(slot.Buffer, ring.ConsumerOverflowOffset, destination, destOffset, toCopy);
				destOffset += toCopy;
				ring.ConsumerOverflowOffset += toCopy;
			}

			if (ring.ConsumerOverflowOffset >= slot.Length) {
				ring.ConsumerOverflowTail = null;
				ring.ConsumerOverflowOffset = 0;
				RecycleSlot(ring, slot);
			} else {
				ring.ConsumerOverflowTail = slot;
			}

			return destOffset;
		}

		private ChannelRing CreateRing(int inputChannels, int outputChannels, double sampleRate, int samplesPerFrame, int currentFrameCount)
		{
			var maxQueuedSamples = checked(_maxQueuedFrames * samplesPerFrame * outputChannels);
			var minCapacityFrames = System.Math.Max(_maxQueuedFrames * 2 + 4, MinCapacityFrames);
			var minCapacity = checked(minCapacityFrames * samplesPerFrame * outputChannels);
			var requiredForFrame = checked(currentFrameCount * outputChannels * 2);
			var capacity = System.Math.Max(minCapacity, requiredForFrame);
			var overflowSlotCapacity = checked(System.Math.Max(samplesPerFrame, currentFrameCount) * outputChannels);
			return new ChannelRing(inputChannels, outputChannels, sampleRate, samplesPerFrame, maxQueuedSamples, capacity, overflowSlotCapacity);
		}

		private static unsafe void WriteConvertedSamples(
			float* src,
			int frameCount,
			int inChannels,
			float[] dst,
			int dstOffset,
			int capacity,
			int outChannels,
			float previousGain,
			float targetGain)
		{
			var unityGain = previousGain == 1f && targetGain == 1f;
			var constantGain = previousGain == targetGain;

			if (constantGain && targetGain == 0f) {
				var totalFloats = frameCount * outChannels;
				var firstPart = System.Math.Min(totalFloats, capacity - dstOffset);
				Array.Clear(dst, dstOffset, firstPart);
				var secondPart = totalFloats - firstPart;
				if (secondPart > 0) {
					Array.Clear(dst, 0, secondPart);
				}
				return;
			}

			var pos = dstOffset;
			var gainDelta = targetGain - previousGain;
			var invFrameCount = 1f / frameCount;

			if (inChannels == outChannels) {
				if (unityGain) {
					var totalFloats = frameCount * inChannels;
					var firstPart = System.Math.Min(totalFloats, capacity - pos);
					CopyFloats(src, dst, pos, firstPart);
					var secondPart = totalFloats - firstPart;
					if (secondPart > 0) {
						CopyFloats(src + firstPart, dst, 0, secondPart);
					}
					return;
				}

				for (var s = 0; s < frameCount; s++) {
					var gain = constantGain ? targetGain : previousGain + gainDelta * ((s + 1f) * invFrameCount);
					var srcBase = s * inChannels;
					for (var c = 0; c < inChannels; c++) {
						dst[pos + c] = src[srcBase + c] * gain;
					}
					pos += outChannels;
					if (pos == capacity) {
						pos = 0;
					}
				}
				return;
			}

			if (inChannels == 1 && outChannels == 2) {
				if (unityGain) {
					for (var s = 0; s < frameCount; s++) {
						var v = src[s];
						dst[pos] = v;
						dst[pos + 1] = v;
						pos += 2;
						if (pos == capacity) {
							pos = 0;
						}
					}
				} else {
					for (var s = 0; s < frameCount; s++) {
						var gain = constantGain ? targetGain : previousGain + gainDelta * ((s + 1f) * invFrameCount);
						var v = src[s] * gain;
						dst[pos] = v;
						dst[pos + 1] = v;
						pos += 2;
						if (pos == capacity) {
							pos = 0;
						}
					}
				}
				return;
			}

			if (inChannels == 2 && outChannels == 1) {
				if (unityGain) {
					for (var s = 0; s < frameCount; s++) {
						var srcBase = s * 2;
						dst[pos] = 0.5f * (src[srcBase] + src[srcBase + 1]);
						pos++;
						if (pos == capacity) {
							pos = 0;
						}
					}
				} else {
					for (var s = 0; s < frameCount; s++) {
						var gain = constantGain ? targetGain : previousGain + gainDelta * ((s + 1f) * invFrameCount);
						var srcBase = s * 2;
						dst[pos] = 0.5f * (src[srcBase] + src[srcBase + 1]) * gain;
						pos++;
						if (pos == capacity) {
							pos = 0;
						}
					}
				}
				return;
			}

			if (outChannels == 1) {
				var invInChannels = 1f / inChannels;
				for (var s = 0; s < frameCount; s++) {
					var gain = unityGain ? 1f : (constantGain ? targetGain : previousGain + gainDelta * ((s + 1f) * invFrameCount));
					var srcBase = s * inChannels;
					var sum = 0f;
					for (var c = 0; c < inChannels; c++) {
						sum += src[srcBase + c];
					}
					dst[pos] = sum * invInChannels * gain;
					pos++;
					if (pos == capacity) {
						pos = 0;
					}
				}
				return;
			}

			if (inChannels == 1) {
				for (var s = 0; s < frameCount; s++) {
					var gain = unityGain ? 1f : (constantGain ? targetGain : previousGain + gainDelta * ((s + 1f) * invFrameCount));
					var v = src[s] * gain;
					dst[pos] = v;
					dst[pos + 1] = v;
					for (var c = 2; c < outChannels; c++) {
						dst[pos + c] = 0f;
					}
					pos += outChannels;
					if (pos == capacity) {
						pos = 0;
					}
				}
				return;
			}

			var copyChannels = System.Math.Min(inChannels, outChannels);
			for (var s = 0; s < frameCount; s++) {
				var gain = unityGain ? 1f : (constantGain ? targetGain : previousGain + gainDelta * ((s + 1f) * invFrameCount));
				var srcBase = s * inChannels;
				for (var c = 0; c < copyChannels; c++) {
					dst[pos + c] = src[srcBase + c] * gain;
				}
				for (var c = copyChannels; c < outChannels; c++) {
					dst[pos + c] = 0f;
				}
				pos += outChannels;
				if (pos == capacity) {
					pos = 0;
				}
			}
		}

		private static unsafe void CopyFloats(float* src, float[] dst, int dstOffset, int count)
		{
			if (count <= 0) {
				return;
			}
			fixed (float* dstPtr = &dst[dstOffset]) {
				Buffer.MemoryCopy(src, dstPtr, (long)count * sizeof(float), (long)count * sizeof(float));
			}
		}
	}
}
