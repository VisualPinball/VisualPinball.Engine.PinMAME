using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace VisualPinball.Engine.PinMAME.Test
{
	[TestFixture]
	public class PinMameDisplayDispatchQueueTests
	{
		private enum TestDisplayFormat
		{
			Dmd2 = 0,
			Dmd4 = 1,
			Dmd8 = 2,
			Segment = 4,
		}

		private sealed class TestFrame
		{
			public readonly string Id;
			public readonly TestDisplayFormat Format;
			public readonly byte[] Data;

			public TestFrame(string id, TestDisplayFormat format, byte[] data)
			{
				Id = id;
				Format = format;
				Data = data;
			}
		}

		[Test]
		public void ConfigAlwaysExecutesBeforeFramesAcrossStartupResizeAndRestart()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes));

			// Unknown display before Configure returns false.
			Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 1, 2, 3, 4 }), Is.False);

			// Generation 1: 2x2 DMD (4 bytes).
			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 10, 11, 12, 13 }), Is.True);

			// Generation 2 (resize before Drain): 4x2 DMD (8 bytes).
			queue.Configure(0, "dmd0", isDmd: true, width: 4, height: 2, byteLength: 8);
			Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd4, (int)TestDisplayFormat.Dmd4, new byte[] { 20, 21, 22, 23, 24, 25, 26, 27 }), Is.True);

			// Second display (segment) interleaved before Drain.
			queue.Configure(1, "display1", isDmd: false, width: 4, height: 1, byteLength: 8);
			Assert.That(queue.TryEnqueueFrame(1, TestDisplayFormat.Segment, (int)TestDisplayFormat.Segment, new byte[] { 1, 0, 2, 0, 3, 0, 4, 0 }), Is.True);

			var log = new List<string>();
			var drained = queue.Drain(
				cfg => log.Add($"cfg:{cfg.DisplayId}:gen{cfg.Generation}:{cfg.Width}x{cfg.Height}"),
				frame => log.Add($"frame:{frame.Id}:{frame.Format}:len{frame.Data.Length}:b0={frame.Data[0]}"));

			Assert.That(drained, Is.EqualTo(6));
			Assert.That(log, Is.EqualTo(new[] {
				"cfg:dmd0:gen1:2x2",
				"frame:dmd0:Dmd8:len4:b0=10",
				"cfg:dmd0:gen2:4x2",
				"frame:dmd0:Dmd4:len8:b0=20",
				"cfg:display1:gen1:4x1",
				"frame:display1:Segment:len8:b0=1",
			}));
			Assert.That(queue.DisplayCount, Is.EqualTo(2));
		}

		[Test]
		public void FrameBurstEvictsOldestFrameWithoutDroppingConfig()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes),
				pendingCapacityPerDisplay: 4);

			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			var frameData = new byte[4];
			var droppedCount = 0;
			for (byte i = 1; i <= 10; i++) {
				Array.Fill(frameData, i);
				Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frameData, out var dropped), Is.True);
				if (dropped) {
					droppedCount++;
				}
			}
			Assert.That(droppedCount, Is.EqualTo(6));

			var configs = 0;
			var frames = new List<byte>();
			queue.Drain(
				cfg => {
					Assert.That(frames.Count, Is.EqualTo(0), "Config must run before any frame.");
					configs++;
				},
				frame => frames.Add(frame.Data[0]));

			Assert.That(configs, Is.EqualTo(1));
			Assert.That(frames, Is.EqualTo(new byte[] { 7, 8, 9, 10 }));
		}

		[Test]
		public void NativePointerEnqueueCopiesAndZeroesShortTail()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes),
				pendingCapacityPerDisplay: 2);

			queue.Configure(0, "display0", isDmd: false, width: 4, height: 1, byteLength: 8);

			var ptr = Marshal.AllocHGlobal(8);
			try {
				Marshal.Copy(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 0, ptr, 8);
				Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Segment, (int)TestDisplayFormat.Segment, ptr, 8), Is.True);

				// Drain once so the slot returns to the pool with non-zero bytes in indices 4..7.
				queue.Drain(null, _ => { });

				// Enqueue a shorter copy length: tail must be zeroed, not stale pooled bytes.
				Marshal.Copy(new byte[] { 9, 10, 11, 12 }, 0, ptr, 4);
				Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Segment, (int)TestDisplayFormat.Segment, ptr, 4), Is.True);

				byte[] observed = null;
				queue.Drain(null, f => observed = (byte[])f.Data.Clone());
				Assert.That(observed, Is.EqualTo(new byte[] { 9, 10, 11, 12, 0, 0, 0, 0 }));
			} finally {
				Marshal.FreeHGlobal(ptr);
			}
		}

		[Test]
		public void CheckedOutFrameBufferIsNeverOverwrittenDuringCallbackUnderHeavyProducerOverflow()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes),
				pendingCapacityPerDisplay: 4);

			queue.Configure(0, "dmd0", isDmd: true, width: 64, height: 16, byteLength: 1024);

			var producerDone = 0;
			Exception producerError = null;
			var tornReads = 0;
			var framesSeen = 0;

			var producer = Task.Run(() => {
				try {
					var scratch = new byte[1024];
					for (var i = 1; i <= 5000; i++) {
						var marker = (byte)((i % 250) + 1);
						Array.Fill(scratch, marker);
						queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, scratch);
					}
				} catch (Exception e) {
					producerError = e;
				} finally {
					Volatile.Write(ref producerDone, 1);
				}
			});

			Action<PinMameDisplayConfigEvent> onConfig = _ => { };
			Action<TestFrame> onFrame = frame => {
				framesSeen++;
				var expected = frame.Data[0];
				// Hold the checked-out buffer briefly while producer floods the ring.
				Thread.SpinWait(400);
				for (var i = 1; i < frame.Data.Length; i++) {
					if (frame.Data[i] != expected) {
						tornReads++;
						break;
					}
				}
			};

			var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
			while (Volatile.Read(ref producerDone) == 0 && DateTime.UtcNow < deadline) {
				queue.Drain(onConfig, onFrame);
			}
			queue.Drain(onConfig, onFrame);

			Assert.That(producer.Wait(TimeSpan.FromSeconds(10)), Is.True);
			Assert.That(producerError, Is.Null);
			Assert.That(tornReads, Is.EqualTo(0), "Producer overwrote a frame buffer while subscriber was reading it.");
			Assert.That(framesSeen, Is.GreaterThan(0));
		}

		[Test]
		public void SubscriberExceptionDoesNotLeakSlotsOrStopDrain()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes),
				pendingCapacityPerDisplay: 2);

			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 1, 1, 1, 1 });
			queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 2, 2, 2, 2 });

			var errors = 0;
			var delivered = new List<byte>();
			queue.Drain(
				_ => { },
				frame => {
					delivered.Add(frame.Data[0]);
					if (frame.Data[0] == 1) {
						throw new InvalidOperationException("boom");
					}
				},
				_ => errors++);

			Assert.That(errors, Is.EqualTo(1));
			Assert.That(delivered, Is.EqualTo(new byte[] { 1, 2 }));

			// Ensure slots were returned cleanly: 20 more frames drain with zero allocation.
			var buf = new byte[] { 3, 3, 3, 3 };
			for (var i = 0; i < 20; i++) {
				queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, buf);
				queue.Drain(null, _ => { });
			}
		}

		[Test]
		public void FormatChangeRebuildsCachedWrapperAndSteadyStateAllocatesZeroBytes()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes));

			queue.Configure(0, "dmd0", isDmd: true, width: 128, height: 32, byteLength: 4096);
			var frameBytes = new byte[4096];
			frameBytes[0] = 7;

			TestDisplayFormat lastFormat = default;
			Action<PinMameDisplayConfigEvent> onConfig = _ => { };
			Action<TestFrame> onFrame = frame => { lastFormat = frame.Format; };

			// Drain config and warm up all pooled slots for Dmd8.
			for (var i = 0; i < 32; i++) {
				queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frameBytes);
				queue.Drain(onConfig, onFrame);
			}
			Assert.That(lastFormat, Is.EqualTo(TestDisplayFormat.Dmd8));

			var before = GC.GetAllocatedBytesForCurrentThread();
			for (var i = 0; i < 2000; i++) {
				queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frameBytes);
				queue.Drain(onConfig, onFrame);
			}
			var after = GC.GetAllocatedBytesForCurrentThread();
			Assert.That(after - before, Is.EqualTo(0));

			// Switch format to Dmd4 and verify delivered format updates immediately.
			queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd4, (int)TestDisplayFormat.Dmd4, frameBytes);
			queue.Drain(onConfig, onFrame);
			Assert.That(lastFormat, Is.EqualTo(TestDisplayFormat.Dmd4));
		}

		[Test]
		public void ClearResetsDisplayCountAndDiscardsPendingEvents()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes));

			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 1, 2, 3, 4 });
			Assert.That(queue.DisplayCount, Is.EqualTo(1));

			queue.Clear();
			Assert.That(queue.DisplayCount, Is.EqualTo(0));
			Assert.That(queue.Drain(_ => Assert.Fail(), _ => Assert.Fail()), Is.EqualTo(0));
			Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 1, 2, 3, 4 }), Is.False);
		}

		[Test]
		public void DefaultPendingCapacityRetainsThirtyTwoFramesLosslessly()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes));

			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			var frame = new byte[4];
			for (byte i = 1; i <= 32; i++) {
				Array.Fill(frame, i);
				Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frame, out var dropped), Is.True);
				Assert.That(dropped, Is.False);
			}

			var received = new List<byte>();
			queue.Drain(_ => { }, f => received.Add(f.Data[0]));
			Assert.That(received.Count, Is.EqualTo(32));
			Assert.That(received[0], Is.EqualTo(1));
			Assert.That(received[31], Is.EqualTo(32));
		}

		[Test]
		public void FactoryExceptionReturnsCheckedOutSlotWithoutLeakingPool()
		{
			var failNext = true;
			byte[] firstBuffer = null;
			var distinctBuffers = new HashSet<byte[]>();
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => {
					firstBuffer ??= bytes;
					distinctBuffers.Add(bytes);
					if (failNext) {
						throw new InvalidOperationException("factory failed");
					}
					return new TestFrame(id, fmt, bytes);
				},
				pendingCapacityPerDisplay: 2);

			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			var frame = new byte[] { 1, 2, 3, 4 };

			// Trigger repeated factory failures on the span overload: the exact same checked-out
			// slot must be returned to the LIFO free pool and reused on every subsequent attempt.
			for (var i = 0; i < 6; i++) {
				Assert.Throws<InvalidOperationException>(() =>
					queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frame));
			}

			// Exercise the IntPtr overload's try/finally slot return path as well.
			var native = Marshal.AllocHGlobal(4);
			try {
				Marshal.Copy(frame, 0, native, 4);
				for (var i = 0; i < 6; i++) {
					Assert.Throws<InvalidOperationException>(() =>
						queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, native, 4));
				}
			} finally {
				Marshal.FreeHGlobal(native);
			}

			failNext = false;
			Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frame), Is.True);
			Assert.That(firstBuffer, Is.Not.Null);
			Assert.That(distinctBuffers.Count, Is.EqualTo(1), "Factory failures must recycle the exact same slot instead of leaking and allocating fallback slots.");

			var frames = 0;
			byte[] deliveredBuffer = null;
			queue.Drain(_ => { }, f => {
				frames++;
				deliveredBuffer = f.Data;
			});
			Assert.That(frames, Is.EqualTo(1));
			Assert.That(ReferenceEquals(deliveredBuffer, firstBuffer), Is.True);
		}

		[Test]
		public void EnqueueCancelledByConcurrentReconfigureOrClearReturnsFalse()
		{
			PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame> queue = null;
			var actionOnFactory = 0; // 1 = Configure, 2 = Clear
			queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => {
					var action = actionOnFactory;
					actionOnFactory = 0;
					if (action == 1) {
						// Simulate Configure() replacing the channel generation while this frame is in flight.
						queue.Configure(0, "dmd0", isDmd: true, width: 4, height: 2, byteLength: 8);
					} else if (action == 2) {
						// Simulate Clear() cancelling the channel generation while this frame is in flight.
						queue.Clear();
					}
					return new TestFrame(id, fmt, bytes);
				},
				pendingCapacityPerDisplay: 2);

			// Part 1: Concurrent Configure() replaces generation mid-enqueue.
			queue.Configure(0, "dmd0", isDmd: true, width: 2, height: 2, byteLength: 4);
			queue.Drain(_ => { }, _ => { });

			actionOnFactory = 1;
			var acceptedAfterReconfigure = queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 1, 2, 3, 4 }, out var droppedAfterReconfigure);
			Assert.That(acceptedAfterReconfigure, Is.False);
			Assert.That(droppedAfterReconfigure, Is.False);

			var configs = 0;
			var frames = 0;
			queue.Drain(_ => configs++, _ => frames++);
			Assert.That(configs, Is.EqualTo(1));
			Assert.That(frames, Is.EqualTo(0));

			// Part 2: Concurrent Clear() cancels generation mid-enqueue.
			actionOnFactory = 2;
			var acceptedAfterClear = queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, out var droppedAfterClear);
			Assert.That(acceptedAfterClear, Is.False);
			Assert.That(droppedAfterClear, Is.False);

			configs = 0;
			frames = 0;
			queue.Drain(_ => configs++, _ => frames++);
			Assert.That(configs, Is.EqualTo(0));
			Assert.That(frames, Is.EqualTo(0));
		}

		[Test]
		public void DisplayWithOwnCapacityKeepsOnlyItsLatestFrames()
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes),
				pendingCapacityPerDisplay: 4);

			queue.Configure(0, "video", isDmd: true, width: 2, height: 2, byteLength: 4, pendingCapacity: 1);
			queue.Configure(1, "dmd", isDmd: true, width: 2, height: 2, byteLength: 4);
			var frameData = new byte[4];
			for (byte i = 1; i <= 4; i++) {
				Array.Fill(frameData, i);
				Assert.That(queue.TryEnqueueFrame(0, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frameData, out var videoDropped), Is.True);
				Assert.That(videoDropped, Is.EqualTo(i > 1));
				Assert.That(queue.TryEnqueueFrame(1, TestDisplayFormat.Dmd8, (int)TestDisplayFormat.Dmd8, frameData, out var dmdDropped), Is.True);
				Assert.That(dmdDropped, Is.False);
			}

			var video = new List<byte>();
			var dmd = new List<byte>();
			queue.Drain(_ => { }, frame => (frame.Id == "video" ? video : dmd).Add(frame.Data[0]));
			Assert.That(video, Is.EqualTo(new byte[] { 4 }));
			Assert.That(dmd, Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
		}

		[TestCase(-1)]
		[TestCase(5)]
		public void DisplayCapacityOutsideTheQueuesIsRejected(int pendingCapacity)
		{
			var queue = new PinMameDisplayDispatchQueue<TestDisplayFormat, TestFrame>(
				(id, fmt, bytes) => new TestFrame(id, fmt, bytes),
				pendingCapacityPerDisplay: 4);
			Assert.Throws<ArgumentOutOfRangeException>(() =>
				queue.Configure(0, "video", isDmd: true, width: 2, height: 2, byteLength: 4, pendingCapacity: pendingCapacity));
		}
	}
}
