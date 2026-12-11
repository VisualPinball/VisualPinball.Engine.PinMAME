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

			// Warm up full stall + recovery + flush cycles.
			for (var cycle = 0; cycle < 5; cycle++) {
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.Read(dst, 2);
				ring.FlushConsumer();
			}

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var cycle = 0; cycle < 100; cycle++) {
				// Pattern A: physical stall + partial read + second stall + flush (recycles 2 slots in one call).
				for (var i = 0; i < 30; i++) {
					ring.Write(src, 16, 2, 48000, 16, 1f, 1f, out _);
				}
				ring.Read(dst, 2);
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
			Exception producerError = null;
			Exception consumerError = null;
			long totalSamplesRead = 0;
			var invalidSampleSeen = 0;

			var producer = Task.Run(() => {
				try {
					var src = new float[64 * 2];
					for (var iter = 0; iter < totalProducerIterations; iter++) {
						// Encode a recognizable stereo pair (L = +val, R = -val) for every sample in [0..1].
						var baseVal = ((iter % 1000) + 1) * 0.0005f;
						for (var s = 0; s < 64; s++) {
							src[s * 2] = baseVal;
							src[s * 2 + 1] = -baseVal;
						}

						var sampleRate = iter == 4000 ? 44100d : 48000d;
						if (iter == 4000) {
							ring.ConfigureProducer(2, sampleRate, 64);
						}

						ring.Write(src, 64, 2, sampleRate, 64, 1f, 1f, out _);

						if ((iter & 0x3FF) == 0) {
							Thread.SpinWait(50);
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
					var cycle = 0;
					while (Volatile.Read(ref producerDone) == 0 || cycle < 200) {
						cycle++;
						if (cycle == 500) {
							// Simulate consumer plugin takeover flush.
							ring.FlushConsumer();
						} else if (cycle == 1200) {
							// Simulate audio device switch 2ch -> 1ch.
							channels = 1;
							dst = new float[48];
							ring.SetConsumerChannels(channels);
						} else if (cycle == 2000) {
							// Switch back 1ch -> 2ch.
							channels = 2;
							dst = new float[48 * 2];
							ring.SetConsumerChannels(channels);
						}

						var read = ring.Read(dst, channels);
						if (read > 0) {
							totalSamplesRead += read;
							if (channels == 2) {
								for (var i = 0; i < read; i += 2) {
									var l = dst[i];
									var r = dst[i + 1];
									if (float.IsNaN(l) || float.IsNaN(r) || System.Math.Abs(l + r) > 1e-5f || l < 0f || l > 1f) {
										Interlocked.Increment(ref invalidSampleSeen);
									}
								}
							} else {
								// L = +baseVal, R = -baseVal => exact mono average is 0.0f.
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

			Assert.That(Task.WaitAll(new[] { producer, consumer }, TimeSpan.FromSeconds(15)), Is.True, "Audio stress tasks timed out.");
			Assert.That(producerError, Is.Null);
			Assert.That(consumerError, Is.Null);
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
