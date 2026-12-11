using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace VisualPinball.Engine.PinMAME.Test
{
	[TestFixture]
	public class PinMameAudioRingBufferTests
	{
		[Test]
		public void StereoToMonoDownmixesAverageAndPreservesFrameCount()
		{
			var ring = new PinMameAudioRingBuffer();
			Assert.That(ring.SetConsumerChannels(1), Is.True);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 4);

			var stereo = new[] { 0.2f, 0.6f, -0.4f, 0.4f, 1.0f, 0.0f, -0.8f, -0.2f };
			var wrote = ring.Write(stereo, frameCount: 4, inputChannels: 2, sampleRate: 48000, samplesPerFrame: 4, previousGain: 1f, targetGain: 1f, out var dropped);
			Assert.That(wrote, Is.True);
			Assert.That(dropped, Is.EqualTo(0));

			var output = new float[6];
			Array.Fill(output, 99f);
			var read = ring.Read(output, channels: 1);

			Assert.That(read, Is.EqualTo(4));
			Assert.That(output[0], Is.EqualTo(0.4f).Within(1e-6f));
			Assert.That(output[1], Is.EqualTo(0.0f).Within(1e-6f));
			Assert.That(output[2], Is.EqualTo(0.5f).Within(1e-6f));
			Assert.That(output[3], Is.EqualTo(-0.5f).Within(1e-6f));
			Assert.That(output[4], Is.EqualTo(0.0f));
			Assert.That(output[5], Is.EqualTo(0.0f));
		}

		[Test]
		public void MonoToMonoCopiesExactSampleCountWithoutOverread()
		{
			var ring = new PinMameAudioRingBuffer();
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var mono = new[] { 0.1f, 0.2f, 0.3f, 0.4f };
			Assert.That(ring.Write(mono, 4, 1, 48000, 4, 1f, 1f, out var dropped), Is.True);
			Assert.That(dropped, Is.EqualTo(0));

			var output = new float[4];
			Assert.That(ring.Read(output, 1), Is.EqualTo(4));
			Assert.That(output, Is.EqualTo(mono));
		}

		[Test]
		public void MonoToStereoDuplicatesChannelsWithLinearGainRamp()
		{
			var ring = new PinMameAudioRingBuffer();
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var mono = new[] { 1.0f, 1.0f, 1.0f, 1.0f };
			Assert.That(ring.Write(mono, 4, 1, 48000, 4, previousGain: 0.0f, targetGain: 1.0f, out _), Is.True);

			var output = new float[8];
			Assert.That(ring.Read(output, 2), Is.EqualTo(8));
			// Ramp: (s + 1) / 4 => 0.25, 0.50, 0.75, 1.00
			Assert.That(output[0], Is.EqualTo(0.25f).Within(1e-6f));
			Assert.That(output[1], Is.EqualTo(0.25f).Within(1e-6f));
			Assert.That(output[2], Is.EqualTo(0.50f).Within(1e-6f));
			Assert.That(output[3], Is.EqualTo(0.50f).Within(1e-6f));
			Assert.That(output[4], Is.EqualTo(0.75f).Within(1e-6f));
			Assert.That(output[5], Is.EqualTo(0.75f).Within(1e-6f));
			Assert.That(output[6], Is.EqualTo(1.00f).Within(1e-6f));
			Assert.That(output[7], Is.EqualTo(1.00f).Within(1e-6f));
		}

		[Test]
		public void StereoToSurroundZeroesExtraChannels()
		{
			var ring = new PinMameAudioRingBuffer();
			ring.SetConsumerChannels(6);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 2);

			var stereo = new[] { 0.25f, -0.5f, 0.75f, 0.1f };
			Assert.That(ring.Write(stereo, 2, 2, 48000, 2, 1f, 1f, out _), Is.True);

			var output = new float[12];
			Assert.That(ring.Read(output, 6), Is.EqualTo(12));
			Assert.That(output, Is.EqualTo(new[] { 0.25f, -0.5f, 0f, 0f, 0f, 0f, 0.75f, 0.1f, 0f, 0f, 0f, 0f }));
		}

		[Test]
		public void PartialFrameTailsAndWraparoundPreserveExactSampleSequence()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 4);
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 10);

			// Write 10-frame (20-float) blocks and read 7-frame (14-float) blocks across many wraparounds.
			var produced = 0;
			var consumed = 0;
			var src = new float[20];
			var dst = new float[14];

			for (var iter = 0; iter < 120; iter++) {
				for (var f = 0; f < 10; f++) {
					var id = produced++;
					src[f * 2] = id;
					src[f * 2 + 1] = -id;
				}
				Assert.That(ring.Write(src, 10, 2, 48000, 10, 1f, 1f, out var dropped), Is.True);
				Assert.That(dropped, Is.EqualTo(0));

				while (true) {
					var got = ring.Read(dst, 2);
					if (got == 0) {
						break;
					}
					Assert.That(got % 2, Is.EqualTo(0));
					var frames = got / 2;
					for (var f = 0; f < frames; f++) {
						var expected = consumed++;
						Assert.That(dst[f * 2], Is.EqualTo((float)expected));
						Assert.That(dst[f * 2 + 1], Is.EqualTo((float)-expected));
					}
					if (got < dst.Length) {
						break;
					}
				}
			}

			Assert.That(consumed, Is.EqualTo(produced));
		}

		[Test]
		public void ProducerLogicalOverflowSkipsStaleFramesAndPlaysNewestFrame()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 3);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var frame = new float[4];
			// Fill up to maxQueuedFrames (3 frames) with values 1, 2, 3.
			for (var n = 1; n <= 3; n++) {
				Array.Fill(frame, n);
				Assert.That(ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out var dropped), Is.True);
				Assert.That(dropped, Is.EqualTo(0));
			}

			// 4th frame triggers latency drop of stale frames [1, 2, 3] and publishes frame 4.
			Array.Fill(frame, 4f);
			Assert.That(ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out var droppedOnOverflow), Is.True);
			Assert.That(droppedOnOverflow, Is.GreaterThanOrEqualTo(3));

			var output = new float[4];
			Assert.That(ring.Read(output, 1), Is.EqualTo(4));
			Assert.That(output, Is.EqualTo(new[] { 4f, 4f, 4f, 4f }));
		}

		[Test]
		public void StalledConsumerPhysicalOverflowRetainsNewestBlockOnFirstWakeupRead()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var frame = new float[4];
			var overflowCount = 0;
			for (var n = 1; n <= 60; n++) {
				Array.Fill(frame, n);
				Assert.That(ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out var dropped), Is.True);
				if (dropped > 0) {
					overflowCount++;
				}
			}
			Assert.That(overflowCount, Is.GreaterThan(0));

			// Consumer wakes up: its very first read immediately receives the newest block (60),
			// not silence, even across partial-buffer reads.
			var half = new float[2];
			Assert.That(ring.Read(half, 1), Is.EqualTo(2));
			Assert.That(half, Is.EqualTo(new[] { 60f, 60f }));
			Assert.That(ring.Read(half, 1), Is.EqualTo(2));
			Assert.That(half, Is.EqualTo(new[] { 60f, 60f }));

			// Next produced frame immediately flows through the ring with zero drops.
			Array.Fill(frame, 999f);
			Assert.That(ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out var droppedAfterWakeup), Is.True);
			Assert.That(droppedAfterWakeup, Is.EqualTo(0));

			var output = new float[4];
			Assert.That(ring.Read(output, 1), Is.EqualTo(4));
			Assert.That(output, Is.EqualTo(new[] { 999f, 999f, 999f, 999f }));
		}

		[Test]
		public void ProlongedPhysicalOverflowAllocatesZeroBytes()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 16);

			var src = new float[16 * 2];
			// Fill past physical capacity to enter the overflow slot exchange path.
			for (var i = 0; i < 40; i++) {
				ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 500; i++) {
				ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();

			Assert.That(after - before, Is.EqualTo(0));
		}

		[Test]
		public void PhysicalOverflowSlotAdvancesPastAllStaleRingSamplesAndNeverPlaysStaleBlocks()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var frame = new float[4];
			// Fill 25 blocks (capacity = 24 blocks = 96 samples): block 25 enters PendingOverflowSlot.
			for (var n = 1; n <= 25; n++) {
				Array.Fill(frame, n);
				ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);
			}

			// Large read buffer (16 floats = 4 blocks): must receive ONLY block 25 and silence,
			// NEVER stale ring blocks (21..24) after block 25.
			var dst = new float[16];
			var read = ring.Read(dst, 1);
			Assert.That(read, Is.EqualTo(4));
			Assert.That(dst[0..4], Is.EqualTo(new[] { 25f, 25f, 25f, 25f }));
			for (var i = 4; i < dst.Length; i++) {
				Assert.That(dst[i], Is.EqualTo(0f));
			}
		}

		[Test]
		public void NewerLogicalOverflowSupersedesOlderPendingPhysicalOverflowSlot()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var frame = new float[4];
			// Stall into physical overflow: block 25 lands in PendingOverflowSlot.
			for (var n = 1; n <= 25; n++) {
				Array.Fill(frame, n);
				ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);
			}

			// Partial read claims block 25 (2 samples) and frees ReadPos -> ConsumerOverflowTail holds remaining 2 samples.
			var half = new float[2];
			Assert.That(ring.Read(half, 1), Is.EqualTo(2));
			Assert.That(half, Is.EqualTo(new[] { 25f, 25f }));

			// Producer resumes and writes 30 blocks, filling again so block 55 lands in PendingOverflowSlot.
			for (var n = 26; n <= 55; n++) {
				Array.Fill(frame, n);
				ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);
			}

			// Consumer finishes block 25's 2-sample tail ONLY (buffer of size 2), which advances ReadPos
			// without consuming PendingOverflowSlot (block 55) yet.
			Assert.That(ring.Read(half, 1), Is.EqualTo(2));
			Assert.That(half, Is.EqualTo(new[] { 25f, 25f }));

			// Now producer writes 4 more blocks (56..59) hitting a NEWER logical overflow at block 59.
			for (var n = 56; n <= 59; n++) {
				Array.Fill(frame, n);
				ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);
			}

			// Block 58 triggers logical overflow (2 blocks queued: 56, 57), superseding stale block 55,
			// and block 59 queues right behind block 58. Consumer must play 58 then 59 (never stale 55).
			var outBuf = new float[4];
			Assert.That(ring.Read(outBuf, 1), Is.EqualTo(4));
			Assert.That(outBuf, Is.EqualTo(new[] { 58f, 58f, 58f, 58f }));
			Assert.That(ring.Read(outBuf, 1), Is.EqualTo(4));
			Assert.That(outBuf, Is.EqualTo(new[] { 59f, 59f, 59f, 59f }));
		}

		[Test]
		public void RepeatedStallAndRecoveryCyclesAllocateZeroBytes()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 16);

			var src = new float[16 * 2];
			var dst = new float[16 * 2];
			var halfDst = new float[8 * 2];

			// Warm up full stall + partial-tail + flush + recovery cycles.
			for (var cycle = 0; cycle < 5; cycle++) {
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.Read(halfDst, 2);
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.FlushConsumer();
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.Read(dst, 2);
				ring.Read(dst, 2);
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var cycle = 0; cycle < 100; cycle++) {
				// Pattern A: physical stall + partial read (leaves ConsumerOverflowTail populated) +
				// second stall (populates PendingOverflowSlot) + flush (recycles BOTH slots in one call).
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.Read(halfDst, 2);
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.FlushConsumer();

				// Pattern B: physical stall + double read recovery.
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.Read(dst, 2);
				ring.Read(dst, 2);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();

			Assert.That(after - before, Is.EqualTo(0));
		}

		[Test]
		public void VariableFrameSizesJumpDirectlyToReplacementWithoutPlayingUnstartedStaleBlock()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			// Alternate variable frame sizes (4 then 5) so ReadPos lands on a true block boundary (9)
			// that is NOT a multiple of nominal FrameUnitSamples (4).
			ring.Write(new[] { 1f, 1f, 1f, 1f }, 4, 1, 48000, 4, 1f, 1f, out _);
			ring.Write(new[] { 2f, 2f, 2f, 2f, 2f }, 5, 1, 48000, 4, 1f, 1f, out _);

			var consumed = new float[9];
			Assert.That(ring.Read(consumed, 1), Is.EqualTo(9));
			Assert.That(consumed, Is.EqualTo(new[] { 1f, 1f, 1f, 1f, 2f, 2f, 2f, 2f, 2f }));

			// Push blocks 3 (4), 4 (5), 5 (4): block 5 triggers logical overflow (effectiveBuffered = 9 >= 8).
			ring.Write(new[] { 3f, 3f, 3f, 3f }, 4, 1, 48000, 4, 1f, 1f, out _);
			ring.Write(new[] { 4f, 4f, 4f, 4f, 4f }, 5, 1, 48000, 4, 1f, 1f, out _);
			ring.Write(new[] { 5f, 5f, 5f, 5f }, 4, 1, 48000, 4, 1f, 1f, out var dropped);
			Assert.That(dropped, Is.GreaterThan(0));

			// Consumer is at the exact start of discarded block 3 (readPos = 9, 9 % 4 == 1).
			// It must jump directly to block 5 without playing any samples of unstarted block 3.
			var dst = new float[4];
			Assert.That(ring.Read(dst, 1), Is.EqualTo(4));
			Assert.That(dst, Is.EqualTo(new[] { 5f, 5f, 5f, 5f }));
		}

		[Test]
		public void VariableFrameSizesPreservePartiallyReadBlockTailAndSkipUnstartedStaleBlocks()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			// Nominal frame size is 4, followed by a 5-sample block.
			ring.Write(new[] { 1f, 1f, 1f, 1f }, 4, 1, 48000, 4, 1f, 1f, out _);
			ring.Write(new[] { 2f, 2f, 2f, 2f, 2f }, 5, 1, 48000, 4, 1f, 1f, out _);

			// Read 1 sample of the 4-sample block, leaving a 3-sample partial tail.
			var first = new float[1];
			Assert.That(ring.Read(first, 1), Is.EqualTo(1));
			Assert.That(first, Is.EqualTo(new[] { 1f }));

			// Trigger logical overflow with replacement block 3 (4 samples): effectiveBuffered = 8 >= 8.
			ring.Write(new[] { 3f, 3f, 3f, 3f }, 4, 1, 48000, 4, 1f, 1f, out var dropped);
			Assert.That(dropped, Is.GreaterThan(0));

			// Must finish block 1's remaining 3 samples, skip unstarted 5-sample block 2, then play block 3.
			var dst = new float[7];
			Assert.That(ring.Read(dst, 1), Is.EqualTo(7));
			Assert.That(dst, Is.EqualTo(new[] { 1f, 1f, 1f, 3f, 3f, 3f, 3f }));

			// Also verify partial tail preservation when the partially read block itself is non-nominal (5 samples).
			ring.Write(new[] { 4f, 4f, 4f, 4f, 4f }, 5, 1, 48000, 4, 1f, 1f, out _);
			ring.Write(new[] { 5f, 5f, 5f, 5f }, 4, 1, 48000, 4, 1f, 1f, out _);
			var two = new float[2];
			Assert.That(ring.Read(two, 1), Is.EqualTo(2));
			Assert.That(two, Is.EqualTo(new[] { 4f, 4f }));

			// Push block 6 (4) + block 7 (4) to force logical overflow past block 4 & 5.
			ring.Write(new[] { 6f, 6f, 6f, 6f }, 4, 1, 48000, 4, 1f, 1f, out _);
			ring.Write(new[] { 7f, 7f, 7f, 7f }, 4, 1, 48000, 4, 1f, 1f, out var dropped2);
			Assert.That(dropped2, Is.GreaterThan(0));

			// Must finish block 4's exact 3 remaining samples, skip blocks 5 & 6, and play block 7.
			var dst2 = new float[7];
			Assert.That(ring.Read(dst2, 1), Is.EqualTo(7));
			Assert.That(dst2, Is.EqualTo(new[] { 4f, 4f, 4f, 7f, 7f, 7f, 7f }));
		}

		[Test]
		public void ManyShortOneSampleWritesFollowedByFlushStillPreservePartialBlockTail()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 8);

			// Saturate far beyond 128 writes with 1-sample blocks, then flush.
			var oneSample = new[] { 9f };
			for (var i = 0; i < 200; i++) {
				ring.Write(oneSample, 1, 1, 48000, 8, 1f, 1f, out _);
			}
			ring.FlushConsumer();

			// Write nominal 8-sample block 1, read 1 sample, then overflow with blocks 2 and 3.
			var block1 = new[] { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 1f };
			var block2 = new[] { 2f, 2f, 2f, 2f, 2f, 2f, 2f, 2f };
			var block3 = new[] { 3f, 3f, 3f, 3f, 3f, 3f, 3f, 3f };
			ring.Write(block1, 8, 1, 48000, 8, 1f, 1f, out _);

			var first = new float[1];
			Assert.That(ring.Read(first, 1), Is.EqualTo(1));
			Assert.That(first[0], Is.EqualTo(1f));

			ring.Write(block2, 8, 1, 48000, 8, 1f, 1f, out _);
			ring.Write(block3, 8, 1, 48000, 8, 1f, 1f, out _);
			ring.Write(block3, 8, 1, 48000, 8, 1f, 1f, out var dropped);
			Assert.That(dropped, Is.GreaterThan(0));

			var dst = new float[15];
			Assert.That(ring.Read(dst, 1), Is.EqualTo(15));
			Assert.That(dst, Is.EqualTo(new[] { 1f, 1f, 1f, 1f, 1f, 1f, 1f, 3f, 3f, 3f, 3f, 3f, 3f, 3f, 3f }));
		}

		[Test]
		public void LogicalOverflowFinishesPartiallyReadBlockTailBeforeJumpingToNewBlock()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var frame = new float[4];
			Array.Fill(frame, 1f);
			ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);

			// Read first 2 of 4 samples of block 1.
			var half = new float[2];
			Assert.That(ring.Read(half, 1), Is.EqualTo(2));
			Assert.That(half, Is.EqualTo(new[] { 1f, 1f }));

			// Push blocks 2, 3, 4 to force logical overflow on block 4 (effectiveBuffered = 10 >= 8),
			// then block 5 queues right behind block 4.
			for (var n = 2; n <= 5; n++) {
				Array.Fill(frame, n);
				ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);
			}

			// Next read must finish block 1's remaining 2 samples, then immediately jump to block 4,
			// followed by block 5 on the next read.
			var dst = new float[6];
			Assert.That(ring.Read(dst, 1), Is.EqualTo(6));
			Assert.That(dst, Is.EqualTo(new[] { 1f, 1f, 4f, 4f, 4f, 4f }));

			var next = new float[4];
			Assert.That(ring.Read(next, 1), Is.EqualTo(4));
			Assert.That(next, Is.EqualTo(new[] { 5f, 5f, 5f, 5f }));
		}

		[Test]
		public void PhysicalOverflowPreservesPartiallyReadBlockTailBeforeOverflowSlot()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 2);
			ring.SetConsumerChannels(1);
			ring.ConfigureProducer(inputChannels: 1, sampleRate: 48000, samplesPerFrame: 4);

			var frame = new float[4];
			Array.Fill(frame, 1f);
			ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);

			// Read first 2 of 4 samples of block 1.
			var half = new float[2];
			Assert.That(ring.Read(half, 1), Is.EqualTo(2));
			Assert.That(half, Is.EqualTo(new[] { 1f, 1f }));

			// Flood into physical overflow (block 26 lands in PendingOverflowSlot).
			for (var n = 2; n <= 26; n++) {
				Array.Fill(frame, n);
				ring.Write(frame, 4, 1, 48000, 4, 1f, 1f, out _);
			}

			// Next read must finish block 1's remaining 2 samples, then play block 26 from the overflow slot.
			var dst = new float[6];
			Assert.That(ring.Read(dst, 1), Is.EqualTo(6));
			Assert.That(dst, Is.EqualTo(new[] { 1f, 1f, 26f, 26f, 26f, 26f }));
		}

		[Test]
		public void ConsumerPluginTakeoverFlushDiscardsQueuedAudio()
		{
			var ring = new PinMameAudioRingBuffer();
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 4);

			var src = new[] { 1f, 1f, 2f, 2f, 3f, 3f, 4f, 4f };
			Assert.That(ring.Write(src, 4, 2, 48000, 4, 1f, 1f, out _), Is.True);

			// Plugin takes over playback: consumer flushes.
			ring.FlushConsumer();

			var dst = new float[8];
			Assert.That(ring.Read(dst, 2), Is.EqualTo(0));

			// Plugin hands playback back: new frames play immediately.
			var next = new[] { 5f, 5f, 6f, 6f, 7f, 7f, 8f, 8f };
			Assert.That(ring.Write(next, 4, 2, 48000, 4, 1f, 1f, out _), Is.True);
			Assert.That(ring.Read(dst, 2), Is.EqualTo(8));
			Assert.That(dst, Is.EqualTo(next));
		}

		[Test]
		public void ChannelAndSampleRateChangesDiscardStaleFormatAndReconfigure()
		{
			var ring = new PinMameAudioRingBuffer();
			Assert.That(ring.SetConsumerChannels(2), Is.True);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 44100, samplesPerFrame: 4);

			var stereo = new[] { 1f, 2f, 3f, 4f, 5f, 6f, 7f, 8f };
			Assert.That(ring.Write(stereo, 4, 2, 44100, 4, 1f, 1f, out _), Is.True);

			// Sample rate change on producer discards old 44.1 kHz audio.
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 4);
			var dst = new float[8];
			Assert.That(ring.Read(dst, 2), Is.EqualTo(0));

			Assert.That(ring.Write(stereo, 4, 2, 48000, 4, 1f, 1f, out _), Is.True);

			// Consumer switches from stereo to mono: old stereo ring is flushed and ignored.
			Assert.That(ring.SetConsumerChannels(1), Is.True);
			var monoDst = new float[4];
			Assert.That(ring.Read(monoDst, 1), Is.EqualTo(0));

			// Next producer write reconfigures for mono output cleanly.
			Assert.That(ring.Write(stereo, 4, 2, 48000, 4, 1f, 1f, out _), Is.True);
			Assert.That(ring.Read(monoDst, 1), Is.EqualTo(4));
			Assert.That(monoDst, Is.EqualTo(new[] { 1.5f, 3.5f, 5.5f, 7.5f }));
		}

		[Test]
		public void ConcurrentProducerAndConsumerStressRemainsRaceFreeAcrossOverflowsFlushesAndChannelChanges()
		{
			var ring = new PinMameAudioRingBuffer(maxQueuedFrames: 6);
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 64);

			const int totalProducerIterations = 8000;
			var producerDone = 0;
			var consumerStage = 0; // 1 = flushed, 2 = mono, 3 = back to stereo, 4 = ready for rate switch, 5 = verified post-rate-switch stereo reads
			var stopTasks = 0;
			Exception producerError = null;
			Exception consumerError = null;
			long totalSamplesRead = 0;
			long postFlushStereoSamplesRead = 0;
			long monoSamplesRead = 0;
			long postMonoStereoSamplesRead = 0;
			long postRateSwitchSamplesRead = 0;
			var invalidSampleSeen = 0;

			var producer = Task.Run(() => {
				try {
					var src = new float[64 * 2];
					var iter = 0;
					var switchedSampleRate = false;
					while ((iter < totalProducerIterations || Volatile.Read(ref consumerStage) < 5) && Volatile.Read(ref stopTasks) == 0) {
						if (!switchedSampleRate && Volatile.Read(ref consumerStage) >= 4) {
							switchedSampleRate = true;
							ring.ConfigureProducer(2, 44100d, 64);
						}

						var sampleRate = switchedSampleRate ? 44100d : 48000d;
						// Encode recognizable complementary stereo pairs (L + R == 0):
						// 48 kHz uses L = +val, R = -val; 44.1 kHz uses L = -val, R = +val.
						var baseVal = ((iter % 1000) + 1) * 0.0005f;
						var left = sampleRate == 44100d ? -baseVal : baseVal;
						for (var s = 0; s < 64; s++) {
							src[s * 2] = left;
							src[s * 2 + 1] = -left;
						}

						ring.Write(src, 64, 2, sampleRate, 64, 1f, 1f, out _);
						iter++;

						if ((iter & 0xFF) == 0) {
							Thread.Yield();
						}
					}
				} catch (Exception e) {
					producerError = e;
				} finally {
					Volatile.Write(ref producerDone, 1);
				}
			});

			var consumer = Task.Run(() => {
				try {
					var channels = 2;
					var dst = new float[48 * 2];
					var stage = 0;
					var stageCycles = 0;
					while (Volatile.Read(ref producerDone) == 0 && Volatile.Read(ref stopTasks) == 0) {
						stageCycles++;
						if (stage == 0 && stageCycles >= 200 && totalSamplesRead > 0) {
							// Simulate consumer plugin takeover flush.
							ring.FlushConsumer();
							stage = 1;
							stageCycles = 0;
							Volatile.Write(ref consumerStage, 1);
						} else if (stage == 1 && stageCycles >= 200 && postFlushStereoSamplesRead > 0) {
							// Simulate audio device switch 2ch -> 1ch.
							channels = 1;
							dst = new float[48];
							ring.SetConsumerChannels(channels);
							stage = 2;
							stageCycles = 0;
							Volatile.Write(ref consumerStage, 2);
						} else if (stage == 2 && stageCycles >= 200 && monoSamplesRead > 0) {
							// Switch back 1ch -> 2ch.
							channels = 2;
							dst = new float[48 * 2];
							ring.SetConsumerChannels(channels);
							stage = 3;
							stageCycles = 0;
							Volatile.Write(ref consumerStage, 3);
						} else if (stage == 3 && stageCycles >= 200 && postMonoStereoSamplesRead > 0) {
							// Signal producer to switch sample rate 48 kHz -> 44.1 kHz.
							stage = 4;
							stageCycles = 0;
							Volatile.Write(ref consumerStage, 4);
						} else if (stage == 4 && stageCycles >= 200 && postRateSwitchSamplesRead > 0) {
							stage = 5;
							stageCycles = 0;
							Volatile.Write(ref consumerStage, 5);
						}

						var read = ring.Read(dst, channels);
						if (read > 0) {
							totalSamplesRead += read;
							if (channels == 2) {
								if (stage == 1) {
									postFlushStereoSamplesRead += read;
								} else if (stage == 3) {
									postMonoStereoSamplesRead += read;
								}
								for (var i = 0; i < read; i += 2) {
									var l = dst[i];
									var r = dst[i + 1];
									if (float.IsNaN(l) || float.IsNaN(r) || System.Math.Abs(l + r) > 1e-5f || System.Math.Abs(l) > 1f) {
										Interlocked.Increment(ref invalidSampleSeen);
									} else if (stage < 4 && l <= 0f) {
										Interlocked.Increment(ref invalidSampleSeen);
									} else if (stage >= 4 && l < 0f) {
										postRateSwitchSamplesRead += 2;
									}
								}
							} else {
								monoSamplesRead += read;
								// L + R == 0 => exact mono average is 0.0f.
								for (var i = 0; i < read; i++) {
									var m = dst[i];
									if (float.IsNaN(m) || System.Math.Abs(m) > 1e-5f) {
										Interlocked.Increment(ref invalidSampleSeen);
									}
								}
							}
						} else {
							Thread.Yield();
						}
					}
				} catch (Exception e) {
					consumerError = e;
				}
			});

			try {
				Assert.That(Task.WaitAll(new[] { producer, consumer }, TimeSpan.FromSeconds(15)), Is.True, "Audio stress tasks timed out.");
			} finally {
				Volatile.Write(ref stopTasks, 1);
				Task.WaitAll(new[] { producer, consumer }, TimeSpan.FromSeconds(2));
			}

			Assert.That(producerError, Is.Null);
			Assert.That(consumerError, Is.Null);
			Assert.That(Volatile.Read(ref consumerStage), Is.EqualTo(5), "Consumer did not execute flush, channel transitions, and sample-rate switch.");
			Assert.That(postFlushStereoSamplesRead, Is.GreaterThan(0), "Consumer did not read stereo samples after plugin flush.");
			Assert.That(monoSamplesRead, Is.GreaterThan(0), "Consumer did not read mono-downmixed samples during channel switch.");
			Assert.That(postMonoStereoSamplesRead, Is.GreaterThan(0), "Consumer did not read stereo samples after switching back from mono.");
			Assert.That(postRateSwitchSamplesRead, Is.GreaterThan(0), "Consumer did not read stereo samples after the 48 kHz -> 44.1 kHz rate switch.");
			Assert.That(invalidSampleSeen, Is.EqualTo(0), "Observed torn or corrupted audio samples.");
			Assert.That(totalSamplesRead, Is.GreaterThan(0));
		}

		[Test]
		public void SteadyStateWriteAndReadAllocateZeroBytes()
		{
			var ring = new PinMameAudioRingBuffer();
			ring.SetConsumerChannels(2);
			ring.ConfigureProducer(inputChannels: 2, sampleRate: 48000, samplesPerFrame: 800);

			var src = new float[800 * 2];
			var dst = new float[800 * 2];

			// Warm up JIT and ring allocation.
			for (var i = 0; i < 32; i++) {
				ring.Write(src, 800, 2, 48000, 800, 0.5f, 1.0f, out _);
				ring.Read(dst, 2);
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 2000; i++) {
				ring.Write(src, 800, 2, 48000, 800, 1.0f, 1.0f, out _);
				ring.Read(dst, 2);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();

			Assert.That(after - before, Is.EqualTo(0));
		}
	}
}
