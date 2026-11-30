// Visual Pinball Engine
// Copyright (C) 2026 freezy and VPE Team
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// ReSharper disable CheckNamespace

using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace VisualPinball.Engine.PinMAME
{
	/// <summary>The element types of PinMAME's real-time feed, mapped one to one onto the plugin contract's kinds.</summary>
	internal enum PinMameOutputKind
	{
		Solenoid,
		Switch,
		Lamp,
		GeneralIllumination,
		/// <summary>A user mech: number <c>n</c> is mech <c>n</c>'s position, number <c>-n</c> its speed.</summary>
		Mech,
		/// <summary>
		/// The feed lost values: number is <see cref="PinMameRealtimeOutputs.OverflowOutputs"/> or
		/// <see cref="PinMameRealtimeOutputs.OverflowLamps"/>, value how many. The latest values that differ follow.
		/// </summary>
		Overflow,
	}

	/// <summary>How a game numbers its switches and lamps, which decides where a number sits in PinMAME's matrix.</summary>
	internal enum PinMameSwitchNumbering
	{
		/// <summary>The driver converts numbers its own way, which VPE does not know: nothing is read from the matrix.</summary>
		Unknown,
		/// <summary>Williams WPC: column * 10 + row, such as 11..88, with the cabinet switches in column 0 (1..8).</summary>
		Wpc,
		/// <summary>
		/// PinMAME's default, used by Williams System 3 to 11, Data East, Whitestar, SAM, Bally and Wico: column * 8 + row
		/// - 7, so 1..64 for the matrix and -7..0 for the cabinet switches.
		/// </summary>
		Sequential,
	}

	/// <summary>
	/// PinMAME's switch matrix and standard lamp matrix, and the conversions between their positions and the numbers the
	/// API takes (pinmame/src/wpc/core.c, core_swSeq2m and wpc.c, wpc_sw2m).
	/// </summary>
	internal static class PinMameSwitchMatrix
	{
		/// <summary>Switch columns in PinMAME's matrix (CORE_MAXSWCOL), cabinet, flipper and custom columns included.</summary>
		public const int Columns = 16;
		/// <summary>Switches per column.</summary>
		public const int Rows = 8;
		/// <summary>Positions in the switch matrix. libpinmame does not check the numbers it is given, so only these are read.</summary>
		public const int Size = Columns * Rows;
		/// <summary>Lamps of the standard lamp matrix (CORE_STDLAMPCOLS columns of 8).</summary>
		public const int StandardLamps = 64;

		/// <summary>The hardware generations whose drivers keep PinMAME's default conversion (gen.h).</summary>
		private const ulong SequentialGenerations =
			0x000008000ff00 // GEN_ALLS11: System 9 and 11, Data East
			| 0x00000001f0000 // GEN_S7, GEN_S6, GEN_S4, GEN_S3C, GEN_S3
			| 0x0000047e00000 // GEN_ALLBY35: Bally 17 and 35, Stern MPU, Astro, Hankin, Bowling
			| 0x0000030000000 // GEN_BY6803, GEN_BY6803A
			| 0x001c000000000 // GEN_ALLWS: Whitestar
			| 0x0100000000000 // GEN_SAM
			| 0x2000000000000; // GEN_WICO

		/// <summary>The numbering of a hardware generation.</summary>
		public static PinMameSwitchNumbering NumberingOf(ulong generation)
		{
			if ((generation & PinMameOutputModel.GenAllWpc) != 0) {
				return PinMameSwitchNumbering.Wpc;
			}
			return (generation & SequentialGenerations) != 0 ? PinMameSwitchNumbering.Sequential : PinMameSwitchNumbering.Unknown;
		}

		/// <summary>Where a switch number sits in the matrix, if it sits in it at all.</summary>
		/// <returns>False when the number is outside the matrix or the numbering is unknown.</returns>
		public static bool TryIndex(PinMameSwitchNumbering numbering, int number, out int index)
		{
			switch (numbering) {
				case PinMameSwitchNumbering.Wpc: {
					var row = number % 10;
					index = number / 10 * Rows + row - 1;
					return number > 0 && row >= 1 && row <= Rows && index < Size;
				}
				case PinMameSwitchNumbering.Sequential:
					index = number + 7;
					return index >= 0 && index < Size;
				default:
					index = -1;
					return false;
			}
		}

		/// <summary>The switch number of a matrix position, 0 to <see cref="Size"/> - 1, of a known numbering.</summary>
		public static int SwitchNumber(PinMameSwitchNumbering numbering, int index)
			=> numbering == PinMameSwitchNumbering.Wpc ? index / Rows * 10 + index % Rows + 1 : index - 7;

		/// <summary>The lamp number of a standard lamp, 0 to <see cref="StandardLamps"/> - 1, of a known numbering.</summary>
		public static int LampNumber(PinMameSwitchNumbering numbering, int index)
			=> numbering == PinMameSwitchNumbering.Wpc ? (index / Rows + 1) * 10 + index % Rows + 1 : index + 1;
	}

	/// <summary>A lamp or GI change for the main thread, by PinMAME number.</summary>
	internal readonly struct PinMameOutputChange
	{
		public readonly int Id;
		public readonly int Value;

		public PinMameOutputChange(int id, int value)
		{
			Id = id;
			Value = value;
		}

		public override string ToString() => $"{Id}: {Value}";
	}

	/// <summary>Reads PinMAME's state. The lamp and GI reads are destructive: each change is returned once.</summary>
	internal interface IPinMameOutputReader
	{
		/// <summary>Copies the lamps that changed since the last call, at most as many as the arrays hold.</summary>
		/// <returns>How many changes were copied.</returns>
		int ReadChangedLamps(int[] numbers, int[] values);
		/// <summary>Copies the GI strings that changed since the last call, at most as many as the arrays hold.</summary>
		/// <returns>How many changes were copied.</returns>
		int ReadChangedGIs(int[] numbers, int[] values);
		/// <summary>Returns whether a switch is closed. Only called with numbers inside the game's switch matrix.</summary>
		bool ReadSwitch(int number);
	}

	/// <summary>Where the real-time feed goes; the engine forwards it to VPE's real-time listener.</summary>
	internal interface IPinMameOutputSink
	{
		bool BeginSnapshot();
		void SnapshotValue(PinMameOutputKind kind, int number, int value);
		void EndSnapshot();
		void AbortSnapshot();
		void OutputChanged(PinMameOutputKind kind, int number, int value);
	}

	/// <summary>
	/// PinMAME's real-time output feed (DOF) and the main thread's lamp and GI changes, read from PinMAME by one owner.
	/// </summary>
	///
	/// <remarks>
	/// <para>
	/// Three producers feed it. PinMAME's emulation thread reports solenoids and user mechs through
	/// <see cref="Solenoid"/> and <see cref="Mech"/>, and the engine reports the switches it applies through
	/// <see cref="Switch"/>; these go into a lock-free ring with their raw values, before VPE's mapping and the coil
	/// start-up delay, so modulated values survive. Lamps and GI strings are read from PinMAME destructively, so exactly
	/// one owner reads them: <see cref="Poll"/> while a sink is set, <see cref="ReadOnMainThread"/> otherwise, or when the
	/// poll stopped coming. Every read is recorded, for the feed (which the next poll publishes, so a read on the main
	/// thread loses nothing) and for the main thread, which coalesces them with <see cref="DrainMainThreadChanges"/> into
	/// the changes it dispatches to the mapped lamps.
	/// </para>
	/// <para>
	/// Every event takes the next order number, and the latest value of each solenoid, mech and applied switch is kept
	/// with its number, whether or not a sink is set. The poll publishes the ring and the lamp reads merged by that number,
	/// so a lamp read between two coil changes is published between them. It publishes a value only when it is newer than
	/// what it published for the element, and only when it differs from it. So when a queue overflows, the feed publishes
	/// <see cref="PinMameOutputKind.Overflow"/>, then the latest values that differ, and an older entry that a producer was
	/// still writing is skipped when it comes. The main thread dispatches the lamps that differ from what it dispatched.
	/// </para>
	/// <para>
	/// A game is a session, from <see cref="BeginSession"/> to <see cref="EndSession"/>. Either one turns the solenoids,
	/// lamps and GI strings off, discards what the ring and the lamp reads still hold, and forgets the mechs; a new
	/// session's entries are then published in order, starting from that state. Receivers get their snapshot only once
	/// <see cref="Prepare"/> told the feed what the game has: solenoids 1 to 72, GI strings 0 to 7, the standard lamps and
	/// those the table maps or PinMAME reported, the user mechs that reported or are registered, and the whole switch
	/// matrix (or, with an unknown numbering, the mapped switches as the engine applied them). A snapshot that the end of
	/// its session interrupts is aborted.
	/// </para>
	/// <para>
	/// The poll never waits. Producers and the poll share no lock, and the locks between the poll and the main thread are
	/// only tried. Each poll reads the switches PinMAME may change itself (mapped and mech switches) and one more matrix
	/// column, so the whole matrix every 16 polls; a poll that comes late (the frame update's, when no simulation thread
	/// polls) reads the whole matrix. Nothing here allocates after construction, except at session start and in
	/// main-thread lists that grow past their capacity.
	/// </para>
	/// </remarks>
	internal sealed class PinMameRealtimeOutputs
	{
		/// <summary>Solenoid numbers are 1 to 72 (CORE_MODOUT_SOL_MAX).</summary>
		public const int MaxSolenoids = 72;
		/// <summary>GI strings are 0 to 7 (CORE_MODOUT_GI_MAX).</summary>
		public const int MaxGIs = 8;
		/// <summary>User mechs are 1 to 5, as libpinmame reports them.</summary>
		public const int MaxUserMechs = 5;
		/// <summary>Lamp numbers below this keep a state; others pass through without one.</summary>
		public const int TableSize = 2048;
		/// <summary>Entries of the emulation-to-poll ring: solenoids, mechs and applied switches. A power of two.</summary>
		public const int EmulationRingSize = 8192;
		/// <summary>Lamp and GI reads the feed keeps until the poll publishes them.</summary>
		public const int FeedBacklogSize = 16384;
		/// <summary>Entries of the read-to-main-thread ring: lamps and GI strings.</summary>
		public const int MainRingSize = 16384;

		/// <summary>The <see cref="PinMameOutputKind.Overflow"/> of the emulation ring: solenoids, mechs and switches.</summary>
		public const int OverflowOutputs = 1;
		/// <summary>The <see cref="PinMameOutputKind.Overflow"/> of the lamp and GI reads.</summary>
		public const int OverflowLamps = 2;

		/// <summary>After this long without a poll, the main thread reads the lamps itself.</summary>
		private static readonly long StalePollTicks = Stopwatch.Frequency / 4;
		/// <summary>A poll this long after the previous one reads the whole switch matrix, not just one column.</summary>
		private static readonly long SlowPollTicks = Stopwatch.Frequency / 500;

		private const int RingMask = EmulationRingSize - 1;
		private const int RingFull = 1;
		private const int RingFullBefore = 2;
		private const int ResetMarker = -1;
		// switch numbers go down to -7 (sequential cabinet switches)
		internal const int SwitchOffset = 8;
		// order numbers wrap; the poll keeps the ones it compares within this distance of the current one
		private const int OrderWindow = 1 << 29;
		private const int PollsPerOrderRefresh = 1024;

		private struct Slot
		{
			public long Sequence;
			public int Epoch;
			public int Order;
			public int Kind;
			public int Number;
			public int Value;
		}

		private struct Entry
		{
			public int Kind;
			public int Number;
			public int Value;
			public int Order;
		}

		/// <summary>What the feed knows of the running game. Replaced as a whole.</summary>
		private sealed class Session
		{
			public static readonly Session None = new(PinMameSwitchNumbering.Unknown, System.Array.Empty<int>(), System.Array.Empty<int>(), false);

			public readonly PinMameSwitchNumbering Numbering;
			/// <summary>Matrix positions read on every poll.</summary>
			public readonly int[] Polled;
			/// <summary>Switch numbers in the snapshot.</summary>
			public readonly int[] Snapshot;
			/// <summary>Whether receivers may get their snapshot.</summary>
			public readonly bool Ready;

			public Session(PinMameSwitchNumbering numbering, int[] polled, int[] snapshot, bool ready)
			{
				Numbering = numbering;
				Polled = polled;
				Snapshot = snapshot;
				Ready = ready;
			}
		}

		private readonly IPinMameOutputReader _reader;
		private IPinMameOutputSink _sink;
		private Session _session = Session.None;

		// ---- emulation-to-poll ring: bounded, lock-free, any number of producers, the poll consumes
		private readonly Slot[] _ring = new Slot[EmulationRingSize];
		private long _enqueuePosition;
		private long _dequeuePosition;
		private int _ringEnabled;
		// RingFull while producers drop, RingFullBefore when an earlier session's loss is still to be published
		private int _ringOverflowed;
		private int _ringDropped;
		// a new session or sink: entries stamped with an earlier one are discarded
		private int _epoch;
		private int _sinks;
		private int _sessions;
		private int _sessionOrder;
		// the latest value of each element with its order number (packed, see Pack), whether a sink is set or not
		private readonly long[] _latestSolenoids = new long[MaxSolenoids + 1];
		private readonly long[] _latestMechPositions = new long[MaxUserMechs + 1];
		private readonly long[] _latestMechSpeeds = new long[MaxUserMechs + 1];
		private readonly bool[] _latestMechKnown = new bool[MaxUserMechs + 1];
		private readonly long[] _latestSwitches = new long[TableSize];
		// a packed open switch can be 0, so whether a switch was ever applied is kept apart
		private readonly bool[] _latestSwitchKnown = new bool[TableSize];
		private readonly bool[] _userMechRegistered = new bool[MaxUserMechs + 1];

		// ---- the feed's tables: what the live receivers saw, and the order of the value. Poll only.
		private readonly object _pollLock = new();
		// a snapshot's last session check and its end, against a session change: a stop never waits for a whole poll
		private readonly object _commitLock = new();
		private int _pollEpoch;
		private int _pollSinks;
		private int _pollSessions;
		private int _polls;
		private readonly int[] _feedSolenoids = new int[MaxSolenoids + 1];
		private readonly int[] _feedSolenoidOrders = new int[MaxSolenoids + 1];
		private readonly int[] _feedMechPositions = new int[MaxUserMechs + 1];
		private readonly int[] _feedMechPositionOrders = new int[MaxUserMechs + 1];
		private readonly int[] _feedMechSpeeds = new int[MaxUserMechs + 1];
		private readonly int[] _feedMechSpeedOrders = new int[MaxUserMechs + 1];
		private readonly bool[] _feedMechKnown = new bool[MaxUserMechs + 1];
		private readonly int[] _feedLamps = new int[TableSize];
		private readonly int[] _feedGIs = new int[MaxGIs];
		private readonly byte[] _feedSwitches = new byte[TableSize];
		private readonly int[] _feedSwitchOrders = new int[TableSize];
		private int _feedResync;
		private int _fullScan;
		private int _scanColumn;
		private long _lastPollTimestamp;
		private readonly System.Func<long> _clock;

		// ---- PinMAME's lamp and GI state, the feed's backlog and the main-thread ring, under _readLock
		private readonly object _readLock = new();
		private readonly int[] _readNumbers = new int[TableSize];
		private readonly int[] _readValues = new int[TableSize];
		private readonly int[] _lamps = new int[TableSize];
		private readonly int[] _gis = new int[MaxGIs];
		private readonly bool[] _lampKnown = new bool[TableSize];
		private int _resetPending;
		// what PinMAME last reported for each lamp and GI string, which is what it compares the next read with: a session
		// that starts without a new run (a soft reset) gets no change for what stayed, so these are its starting values
		private readonly int[] _reportedLamps = new int[TableSize];
		private readonly int[] _reportedGis = new int[MaxGIs];
		private bool _resetReseeds;
		private readonly Entry[] _backlog = new Entry[FeedBacklogSize];
		private int _backlogCount;
		private int _backlogLost;
		private readonly Entry[] _mainRing = new Entry[MainRingSize];
		private int _mainCount;
		private bool _mainOverflow;
		// a reset since the last drain, queued or not: an overflow's diff then starts from nothing dispatched
		private bool _mainReset;

		// ---- main thread's view: what it dispatched. Under _readLock.
		private readonly int[] _mainLamps = new int[TableSize];
		private readonly int[] _mainGIs = new int[MaxGIs];
		private readonly int[] _pendingLamps = new int[TableSize];
		private readonly int[] _pendingGIs = new int[MaxGIs];
		private readonly bool[] _lampDirty = new bool[TableSize];
		private readonly bool[] _giDirty = new bool[MaxGIs];
		private readonly int[] _lampOrder = new int[TableSize];
		private readonly int[] _giOrder = new int[MaxGIs];

		public PinMameRealtimeOutputs(IPinMameOutputReader reader) : this(reader, Stopwatch.GetTimestamp)
		{
		}

		/// <param name="reader">Reads PinMAME's lamps, GI strings and switches.</param>
		/// <param name="clock">The time in <see cref="Stopwatch"/> ticks, which tells a late or stalled poll.</param>
		internal PinMameRealtimeOutputs(IPinMameOutputReader reader, System.Func<long> clock)
		{
			_reader = reader;
			_clock = clock;
			for (var i = 0; i < EmulationRingSize; i++) {
				_ring[i].Sequence = i;
			}
		}

		/// <summary>Whether a sink is set, so the poll owns the lamp and GI reads.</summary>
		public bool HasSink => Volatile.Read(ref _sink) != null;

		/// <summary>Whether receivers get their snapshot: a session runs and <see cref="Prepare"/> was called for it.</summary>
		public bool IsReady => Volatile.Read(ref _session).Ready;

		/// <summary>The switch numbering of the running session.</summary>
		public PinMameSwitchNumbering Numbering => Volatile.Read(ref _session).Numbering;

		/// <summary>
		/// Sets the sink, or null, on the main thread. A new sink starts from a resync of the latest values and discards
		/// what the ring holds; without one the ring stops recording and the main thread reads the lamps again.
		/// </summary>
		public void SetSink(IPinMameOutputSink sink)
		{
			// one handoff under the poll's lock: a poll publishes either all to the old sink or, from the new epoch on, all
			// to the new one
			lock (_readLock) {
				_backlogCount = 0;
				_backlogLost = 0;
				Volatile.Write(ref _sink, sink);
				Volatile.Write(ref _ringEnabled, sink != null ? 1 : 0);
				Interlocked.Increment(ref _sinks);
				Interlocked.Increment(ref _epoch);
				if (sink != null) {
					Volatile.Write(ref _feedResync, 1);
				}
			}
		}

		#region Order numbers

		private static long Pack(int value, int order) => (long)order << 32 | (uint)value;
		private static int ValueOf(long packed) => (int)packed;
		private static int OrderOf(long packed) => (int)(packed >> 32);
		private static bool IsNewer(int order, int than) => order - than > 0;

		// An entry's order number comes from its ring position, so the order is the order of the reservations. A value
		// recorded outside the ring (a lamp read, a value without a sink or while the ring is full) is ordered before the
		// next entry: an even number between two odd ones. Values outside the ring can share a number; the later one wins,
		// so the feed publishes a value whose order is at least the one it has.
		private static int EntryOrder(long position) => (int)(position * 2 + 1);
		private int CurrentOrder => (int)(Volatile.Read(ref _enqueuePosition) * 2);
		// what a switch scan sees comes after everything the poll took from the ring and before everything it did not
		private int ScanOrder => (int)(Volatile.Read(ref _dequeuePosition) * 2);

		/// <summary>Keeps the newer of two values of an element that two threads may report at once; the later one of equals.</summary>
		private static void StoreLatest(ref long latest, int value, int order)
		{
			while (true) {
				var current = Interlocked.Read(ref latest);
				if (current != 0 && IsNewer(OrderOf(current), order)) {
					// a fence like the exchange's, before the producer looks at the ring's state
					Thread.MemoryBarrier();
					return;
				}
				if (Interlocked.CompareExchange(ref latest, Pack(value, order), current) == current) {
					return;
				}
			}
		}

		/// <summary>
		/// Raises every order that is compared later to the window below the current one, so none wraps past it: the feed's,
		/// and the ones kept with the latest values, which producers compare a new value against and a resync publishes.
		/// </summary>
		private void KeepOrdersRecent()
		{
			var floor = CurrentOrder - OrderWindow;
			Raise(_feedSolenoidOrders, floor);
			Raise(_feedMechPositionOrders, floor);
			Raise(_feedMechSpeedOrders, floor);
			Raise(_feedSwitchOrders, floor);
			Raise(_latestSolenoids, floor);
			Raise(_latestMechPositions, floor);
			Raise(_latestMechSpeeds, floor);
			Raise(_latestSwitches, floor);
		}

		/// <summary>
		/// Raises old orders of latest values to just below the feed's floor, keeping each value; a producer that stores
		/// meanwhile wins. Below, because the feed has published each of these values or a newer one (a switch read back,
		/// say), so a resync must not take one of them for a change.
		/// </summary>
		private static void Raise(long[] latest, int floor)
		{
			var order = floor - 1;
			for (var i = 0; i < latest.Length; i++) {
				while (true) {
					var current = Interlocked.Read(ref latest[i]);
					if (current != 0 && !IsNewer(order, OrderOf(current))) {
						break;
					}
					var raised = Pack(ValueOf(current), order);
					if (raised == 0) {
						// 0 is the mark of a value never stored, which every value replaces
						raised = Pack(0, order - 1);
					}
					if (Interlocked.CompareExchange(ref latest[i], raised, current) == current) {
						break;
					}
				}
			}
		}

		private static void Raise(int[] orders, int floor)
		{
			for (var i = 0; i < orders.Length; i++) {
				if (IsNewer(floor, orders[i])) {
					orders[i] = floor;
				}
			}
		}

		#endregion

		#region Producers

		/// <summary>A solenoid's raw value, from the emulation thread.</summary>
		public void Solenoid(int number, int value)
			=> Record(PinMameOutputKind.Solenoid, number, value, (uint)number <= MaxSolenoids ? _latestSolenoids : null, number);

		/// <summary>A user mech's position and speed as VPinMAME integers, from the emulation thread.</summary>
		public void Mech(int number, int position, int speed)
		{
			if (number < 1 || number > MaxUserMechs) {
				return;
			}
			// known before the values, so a resync that sees them sees the mech
			Volatile.Write(ref _latestMechKnown[number], true);
			Record(PinMameOutputKind.Mech, number, position, _latestMechPositions, number);
			Record(PinMameOutputKind.Mech, -number, speed, _latestMechSpeeds, number);
		}

		/// <summary>
		/// A switch the engine applied to PinMAME, from the thread that applied it, the initial ones at game start included.
		/// Kept whether a sink is set or not, so a snapshot has it even where the switches can't be read back.
		/// </summary>
		public void Switch(int number, bool isClosed)
		{
			var slot = number + SwitchOffset;
			if ((uint)slot < TableSize) {
				Volatile.Write(ref _latestSwitchKnown[slot], true);
			}
			Record(PinMameOutputKind.Switch, number, isClosed ? 1 : 0, (uint)slot < TableSize ? _latestSwitches : null, slot);
		}

		/// <summary>
		/// Records a value without waiting: into the ring, where it takes its order number from the slot it reserves, and
		/// into its latest-value table. Without a sink, or while the ring is full, only the table gets it, ordered before the
		/// next slot; a full ring drops everything until the poll published the overflow and resynchronised.
		/// </summary>
		private void Record(PinMameOutputKind kind, int number, int value, long[] latest, int index)
		{
			while (true) {
				if (Volatile.Read(ref _ringEnabled) != 0 && Volatile.Read(ref _ringOverflowed) != RingFull) {
					if (TryEnqueue(kind, number, value, latest, index)) {
						return;
					}
					Interlocked.Exchange(ref _ringOverflowed, RingFull);
				}
				if (latest != null) {
					StoreLatest(ref latest[index], value, CurrentOrder);
				} else {
					Thread.MemoryBarrier();
				}
				if (Volatile.Read(ref _ringEnabled) == 0) {
					return;
				}
				if (Volatile.Read(ref _ringOverflowed) == RingFull) {
					Interlocked.Increment(ref _ringDropped);
					return;
				}
				// the poll resynchronised in between, maybe without this value: record it after all
			}
		}

		/// <summary>Adds an entry to the ring (Vyukov's bounded queue), or returns false when the ring is full.</summary>
		private bool TryEnqueue(PinMameOutputKind kind, int number, int value, long[] latest, int index)
		{
			var epoch = Volatile.Read(ref _epoch);
			var position = Volatile.Read(ref _enqueuePosition);
			while (true) {
				ref var slot = ref _ring[position & RingMask];
				var difference = Volatile.Read(ref slot.Sequence) - position;
				if (difference == 0) {
					var observed = Interlocked.CompareExchange(ref _enqueuePosition, position + 1, position);
					if (observed == position) {
						var order = EntryOrder(position);
						if (latest != null) {
							StoreLatest(ref latest[index], value, order);
						}
						slot.Epoch = epoch;
						slot.Order = order;
						slot.Kind = (int)kind;
						slot.Number = number;
						slot.Value = value;
						Volatile.Write(ref slot.Sequence, position + 1);
						return true;
					}
					position = observed;

				} else if (difference < 0) {
					// full; entries of an earlier session or sink are discarded anyway, so they make room for this one
					if (!TryDiscardStaleHead(epoch)) {
						return false;
					}
					position = Volatile.Read(ref _enqueuePosition);

				} else {
					position = Volatile.Read(ref _enqueuePosition);
				}
			}
		}

		/// <summary>A producer takes the oldest entry off a full ring when it belongs to an earlier session or sink.</summary>
		private bool TryDiscardStaleHead(int epoch)
		{
			var position = Volatile.Read(ref _dequeuePosition);
			ref var slot = ref _ring[position & RingMask];
			if (Volatile.Read(ref slot.Sequence) != position + 1 || slot.Epoch - epoch >= 0) {
				return false;
			}
			if (Interlocked.CompareExchange(ref _dequeuePosition, position + 1, position) == position) {
				Volatile.Write(ref slot.Sequence, position + EmulationRingSize);
			}
			return true;
		}

		private bool TryPeek(out Slot entry, out long position)
		{
			position = Volatile.Read(ref _dequeuePosition);
			ref var slot = ref _ring[position & RingMask];
			if (Volatile.Read(ref slot.Sequence) != position + 1) {
				entry = default;
				return false;
			}
			entry = slot;
			return true;
		}

		/// <summary>Takes the entry the poll peeked at; false when a producer discarded it first, as stale.</summary>
		private bool TryTake(long position)
		{
			if (Interlocked.CompareExchange(ref _dequeuePosition, position + 1, position) != position) {
				return false;
			}
			Volatile.Write(ref _ring[position & RingMask].Sequence, position + EmulationRingSize);
			return true;
		}

		/// <summary>Whether the ring holds entries the poll did not take, a producer may still be writing the first.</summary>
		private bool IsHeadPending => Volatile.Read(ref _dequeuePosition) != Volatile.Read(ref _enqueuePosition);

		#endregion

		#region Game session

		/// <summary>
		/// A game starts, on the emulation thread and before the engine marks it running. Discards what earlier sessions
		/// queued, forgets their mechs, turns solenoids, lamps and GI off as <see cref="EndSession"/> does, and holds back
		/// snapshots until <see cref="Prepare"/>.
		/// </summary>
		/// <param name="numbering">How the game numbers switches and lamps, from its hardware generation.</param>
		public void BeginSession(PinMameSwitchNumbering numbering)
		{
			// a snapshot that checked the old session ends before this, and one that didn't yet sees the new one
			lock (_commitLock) {
				Volatile.Write(ref _session, new Session(numbering, System.Array.Empty<int>(), System.Array.Empty<int>(), false));
			}
			Forget(true);
			if (numbering != PinMameSwitchNumbering.Unknown) {
				for (var index = 0; index < PinMameSwitchMatrix.StandardLamps; index++) {
					MarkLampKnown(PinMameSwitchMatrix.LampNumber(numbering, index));
				}
			}
		}

		/// <summary>
		/// Tells the feed what the game has, once the engine initialized it, and lets receivers have their snapshot. A
		/// receiver that subscribed before waits for this.
		/// </summary>
		/// <param name="switches">
		/// The switches PinMAME may change itself or the table maps. Those inside the matrix are read on every poll; with an
		/// unknown numbering none are read, and the snapshot reports them as the engine applied them.
		/// </param>
		/// <param name="lamps">The lamps the table maps, which the snapshot includes before PinMAME reports them.</param>
		/// <returns>How many distinct switches are outside the game's matrix and are not read.</returns>
		public int Prepare(IEnumerable<int> switches, IEnumerable<int> lamps)
		{
			var numbering = Volatile.Read(ref _session).Numbering;
			var polled = new SortedSet<int>();
			var snapshot = new SortedSet<int>();
			var outside = new HashSet<int>();
			foreach (var number in switches) {
				if (numbering == PinMameSwitchNumbering.Unknown) {
					if ((uint)(number + SwitchOffset) < TableSize) {
						snapshot.Add(number);
					}
				} else if (PinMameSwitchMatrix.TryIndex(numbering, number, out var index)) {
					polled.Add(index);
				} else {
					outside.Add(number);
				}
			}
			if (numbering != PinMameSwitchNumbering.Unknown) {
				for (var index = 0; index < PinMameSwitchMatrix.Size; index++) {
					snapshot.Add(PinMameSwitchMatrix.SwitchNumber(numbering, index));
				}
			}
			foreach (var lamp in lamps) {
				MarkLampKnown(lamp);
			}
			var polledArray = new int[polled.Count];
			polled.CopyTo(polledArray);
			var snapshotArray = new int[snapshot.Count];
			snapshot.CopyTo(snapshotArray);

			Volatile.Write(ref _fullScan, 1);
			Volatile.Write(ref _session, new Session(numbering, polledArray, snapshotArray, true));
			return outside.Count;
		}

		/// <summary>A user mech the table registered, which the snapshot includes even before it reported.</summary>
		public void MarkUserMechRegistered(int number)
		{
			if (number >= 1 && number <= MaxUserMechs) {
				Volatile.Write(ref _userMechRegistered[number], true);
			}
		}

		/// <summary>
		/// The ROM stopped, on the emulation thread: solenoids, lamps and GI strings are off from PinMAME's point of view,
		/// and the feed publishes the zeros; the main thread forgets what it dispatched without dispatching anything. What
		/// the ring and the lamp reads still hold is discarded, mechs are forgotten, and no snapshot is sent until the next
		/// session is prepared. Switches keep their state, since the machine still has it.
		/// </summary>
		public void EndSession()
		{
			// a snapshot that checked the old session ends before this, and one that didn't yet sees the new one
			lock (_commitLock) {
				var session = Volatile.Read(ref _session);
				Volatile.Write(ref _session, new Session(session.Numbering, session.Polled, System.Array.Empty<int>(), false));
			}
			Forget(false);
		}

		private void Forget(bool starts)
		{
			// newer than every earlier entry, and the new session's values are at least as new
			var order = CurrentOrder;
			for (var number = 0; number <= MaxSolenoids; number++) {
				Interlocked.Exchange(ref _latestSolenoids[number], Pack(0, order));
			}
			for (var number = 0; number <= MaxUserMechs; number++) {
				Volatile.Write(ref _latestMechKnown[number], false);
				Interlocked.Exchange(ref _latestMechPositions[number], Pack(0, order));
				Interlocked.Exchange(ref _latestMechSpeeds[number], Pack(0, order));
				Volatile.Write(ref _userMechRegistered[number], false);
			}
			// the poll that sees the new epoch starts the session from this order
			Volatile.Write(ref _sessionOrder, order);
			Interlocked.Increment(ref _sessions);
			Interlocked.Increment(ref _epoch);
			// a ring the earlier session filled takes the new one's values again; its entries make room for them, and the
			// poll still publishes the loss
			Interlocked.CompareExchange(ref _ringOverflowed, RingFullBefore, RingFull);
			// Applied now rather than by the next read: a read between that read's check and its own lamp read would take the
			// new game's first changes, and the reset after it would turn them off. PinMAME reports a state change before the
			// ROM runs and without holding its own lock, so nothing new is read yet and the readers can't wait on this thread.
			lock (_readLock) {
				_resetPending = 1;
				_resetReseeds = starts;
				ApplyPendingReset();
				_resetReseeds = false;
			}
		}

		/// <summary>
		/// PinMAME is about to start a new run, which forgets what it reported: its next reads report every lamp and GI string
		/// that is on. Called before the engine starts the game, unlike a soft reset, which keeps them.
		/// </summary>
		public void BeginRun()
		{
			lock (_readLock) {
				System.Array.Clear(_reportedLamps, 0, _reportedLamps.Length);
				System.Array.Clear(_reportedGis, 0, _reportedGis.Length);
			}
		}

		private void MarkLampKnown(int number)
		{
			if ((uint)number < TableSize) {
				Volatile.Write(ref _lampKnown[number], true);
			}
		}

		#endregion

		#region Poll

		/// <summary>
		/// Publishes what changed since the last poll to the sink, and the snapshot a new receiver asked for. Returns at once
		/// without a sink or while another poll runs; never waits for another thread.
		/// </summary>
		/// <remarks>
		/// A game that ends or restarts in the middle of a poll can still lose a change of that moment: a coil queued behind
		/// one delivered as the game ends, or the first pulse of a new game behind a slot the old game reserved but did not
		/// finish in a full ring, which the receiver sees as an overflow. The element's next change puts its state right, a
		/// missed pulse stays lost, and a receiver that is already live gets no new snapshot. A stopped receiver's gate turns
		/// the outputs off either way.
		/// </remarks>
		/// <param name="running">Whether the ROM runs, so lamps, GI and switches can be read.</param>
		public void Poll(bool running)
		{
			var sink = Volatile.Read(ref _sink);
			if (sink == null || !Monitor.TryEnter(_pollLock)) {
				return;
			}
			try {
				var now = _clock();
				var late = now - Volatile.Read(ref _lastPollTimestamp) > SlowPollTicks;
				Volatile.Write(ref _lastPollTimestamp, now);

				if (!Monitor.TryEnter(_readLock)) {
					// the main thread is coalescing; the ring waits with the lamps, so they stay in order
					return;
				}
				try {
					// the sink is set under this lock, so what this poll publishes goes to the one it belongs to
					sink = Volatile.Read(ref _sink);
					if (sink == null) {
						return;
					}
					// taken before the drain: a session that starts later has values this poll may not have published
					var session = Volatile.Read(ref _session);
					ApplyPendingReset();
					if (running) {
						Read();
					}
					// switches are read once the ring is empty, so what a read sees is newer than every entry published
					var drained = Drain(sink);
					if (Interlocked.Exchange(ref _feedResync, 0) != 0) {
						ResyncLamps(sink);
					}
					var current = drained && Volatile.Read(ref _session) == session;
					if (running && current) {
						ReadSwitches(sink, session, late);
					}
					if (running && current && session.Ready && sink.BeginSnapshot()) {
						try {
							ReadAllSwitches(sink, session.Numbering);
							Snapshot(sink, session);
						} catch {
							// the receivers must not go live on half a snapshot; they get another one
							sink.AbortSnapshot();
							throw;
						}
						// a session change holds the lock only to swap the session, so contention means the game ends or restarts
						if (Monitor.TryEnter(_commitLock)) {
							try {
								if (Volatile.Read(ref _session) == session) {
									sink.EndSnapshot();
								} else {
									// the game ended or restarted meanwhile: the receivers get the next one's snapshot
									sink.AbortSnapshot();
								}
							} finally {
								Monitor.Exit(_commitLock);
							}
						} else {
							sink.AbortSnapshot();
						}
					}
					if (++_polls % PollsPerOrderRefresh == 0) {
						KeepOrdersRecent();
					}
				} finally {
					Monitor.Exit(_readLock);
				}
			} finally {
				Monitor.Exit(_pollLock);
			}
		}

		/// <summary>
		/// Publishes the ring and the lamp reads, merged by order number, then what an overflow requires. Returns whether it
		/// emptied the ring, rather than stopping at an entry a producer is still writing or after a ring's worth.
		/// </summary>
		private bool Drain(IPinMameOutputSink sink)
		{
			var epoch = Volatile.Read(ref _epoch);
			if (epoch != _pollEpoch) {
				ChangeEpoch(sink, epoch);
			}
			// read before draining: what is in the ring now came before the values that were dropped
			var overflowed = Volatile.Read(ref _ringOverflowed) != 0;

			var next = 0;
			var drained = 0;
			bool emptied;
			while (true) {
				var entry = default(Slot);
				var position = 0L;
				var hasEntry = drained < EmulationRingSize && TryPeek(out entry, out position);
				emptied = !hasEntry && drained < EmulationRingSize && !IsHeadPending;
				if (next < _backlogCount) {
					ref var read = ref _backlog[next];
					// without an entry, a lamp read goes first unless a producer is still writing an older entry
					if (hasEntry ? IsNewer(entry.Order, read.Order) : emptied) {
						PublishRead(sink, ref read);
						next++;
						continue;
					}
				}
				if (!hasEntry) {
					break;
				}
				drained++;
				if (!TryTake(position)) {
					// a producer discarded it, as one of an earlier session or sink
					continue;
				}
				if (entry.Epoch != _pollEpoch) {
					if (entry.Epoch - _pollEpoch < 0) {
						continue;
					}
					// a session started or a sink was set while this poll drains
					ChangeEpoch(sink, entry.Epoch);
				}
				switch ((PinMameOutputKind)entry.Kind) {
					case PinMameOutputKind.Solenoid:
						PublishSolenoid(sink, entry.Number, entry.Value, entry.Order);
						break;
					case PinMameOutputKind.Mech:
						PublishMech(sink, entry.Number, entry.Value, entry.Order);
						break;
					case PinMameOutputKind.Switch:
						PublishSwitch(sink, entry.Number, entry.Value, entry.Order);
						break;
				}
			}

			// what waits behind an entry that is still being written goes out with the next poll
			if (next > 0) {
				var rest = _backlogCount - next;
				if (rest > 0) {
					System.Array.Copy(_backlog, next, _backlog, 0, rest);
				}
				_backlogCount = rest;
			}
			if (_backlogCount == 0 && _backlogLost > 0) {
				sink.OutputChanged(PinMameOutputKind.Overflow, OverflowLamps, _backlogLost);
				_backlogLost = 0;
				ResyncLamps(sink);
			}

			if (overflowed) {
				// producers record again from here. The resync covers what they reported meanwhile, and an entry that was
				// still being written is older than what it publishes, so it is skipped when it comes.
				Interlocked.Exchange(ref _ringOverflowed, 0);
				var lost = Interlocked.Exchange(ref _ringDropped, 0);
				sink.OutputChanged(PinMameOutputKind.Overflow, OverflowOutputs, lost > 0 ? lost : 1);
				ResyncFromLatest(sink);
				// switches PinMAME changed itself may be lost too
				Volatile.Write(ref _fullScan, 1);
			}
			return emptied;
		}

		/// <summary>
		/// A new session starts from its beginning, solenoids off and no mechs, and its own entries follow in order. A new
		/// sink then catches up with the latest values (nobody has its snapshot yet). Both can happen between two polls.
		/// </summary>
		private void ChangeEpoch(IPinMameOutputSink sink, int epoch)
		{
			_pollEpoch = epoch;
			var sinks = Volatile.Read(ref _sinks);
			var sessions = Volatile.Read(ref _sessions);
			if (sessions != _pollSessions) {
				_pollSessions = sessions;
				var order = Volatile.Read(ref _sessionOrder);
				for (var number = 1; number <= MaxSolenoids; number++) {
					PublishSolenoid(sink, number, 0, order);
				}
				for (var number = 1; number <= MaxUserMechs; number++) {
					_feedMechKnown[number] = false;
					_feedMechPositions[number] = _feedMechSpeeds[number] = 0;
					_feedMechPositionOrders[number] = _feedMechSpeedOrders[number] = order;
				}
			}
			if (sinks != _pollSinks) {
				_pollSinks = sinks;
				ResyncFromLatest(sink);
			}
		}

		/// <summary>
		/// Publishes each element's latest value that is at least as new as what the feed has and differs from it. After an
		/// overflow, a pulse queued while this runs can be lost with what overflowed; the final value is always right.
		/// </summary>
		private void ResyncFromLatest(IPinMameOutputSink sink)
		{
			for (var number = 1; number <= MaxSolenoids; number++) {
				var latest = Interlocked.Read(ref _latestSolenoids[number]);
				PublishSolenoid(sink, number, ValueOf(latest), OrderOf(latest));
			}
			for (var number = 1; number <= MaxUserMechs; number++) {
				if (!Volatile.Read(ref _latestMechKnown[number])) {
					// a mech the table registers again starts from zero, not from what an earlier game left
					_feedMechKnown[number] = false;
					_feedMechPositions[number] = _feedMechSpeeds[number] = 0;
					continue;
				}
				var position = Interlocked.Read(ref _latestMechPositions[number]);
				var speed = Interlocked.Read(ref _latestMechSpeeds[number]);
				PublishMech(sink, number, ValueOf(position), OrderOf(position));
				PublishMech(sink, -number, ValueOf(speed), OrderOf(speed));
			}
			for (var slot = 0; slot < TableSize; slot++) {
				if (Volatile.Read(ref _latestSwitchKnown[slot])) {
					var latest = Interlocked.Read(ref _latestSwitches[slot]);
					PublishSwitch(sink, slot - SwitchOffset, ValueOf(latest), OrderOf(latest));
				}
			}
		}

		private void PublishSolenoid(IPinMameOutputSink sink, int number, int value, int order)
		{
			if ((uint)number <= MaxSolenoids) {
				if (IsNewer(_feedSolenoidOrders[number], order)) {
					return;
				}
				_feedSolenoidOrders[number] = order;
				if (_feedSolenoids[number] == value) {
					return;
				}
				_feedSolenoids[number] = value;
			}
			sink.OutputChanged(PinMameOutputKind.Solenoid, number, value);
		}

		private void PublishMech(IPinMameOutputSink sink, int number, int value, int order)
		{
			var mech = number < 0 ? -number : number;
			var values = number < 0 ? _feedMechSpeeds : _feedMechPositions;
			var orders = number < 0 ? _feedMechSpeedOrders : _feedMechPositionOrders;
			if (IsNewer(orders[mech], order)) {
				return;
			}
			orders[mech] = order;
			if (_feedMechKnown[mech] && values[mech] == value) {
				return;
			}
			values[mech] = value;
			if (number < 0) {
				// the position comes first, so both are known from the speed on
				_feedMechKnown[mech] = true;
			}
			sink.OutputChanged(PinMameOutputKind.Mech, number, value);
		}

		private void PublishSwitch(IPinMameOutputSink sink, int number, int value, int order)
		{
			var slot = number + SwitchOffset;
			if ((uint)slot < TableSize) {
				if (IsNewer(_feedSwitchOrders[slot], order)) {
					return;
				}
				_feedSwitchOrders[slot] = order;
				if (_feedSwitches[slot] == value) {
					return;
				}
				_feedSwitches[slot] = (byte)value;
			}
			sink.OutputChanged(PinMameOutputKind.Switch, number, value);
		}

		/// <summary>
		/// The switches PinMAME may change itself, and one more column of the matrix. All of it after a session started,
		/// after a loss, and when the poll comes late (then it is the frame update's, so a column each would take long).
		/// </summary>
		private void ReadSwitches(IPinMameOutputSink sink, Session session, bool late)
		{
			var numbering = session.Numbering;
			if (numbering == PinMameSwitchNumbering.Unknown) {
				return;
			}
			if (Interlocked.Exchange(ref _fullScan, 0) != 0 | late) {
				ReadAllSwitches(sink, numbering);
				return;
			}
			var polled = session.Polled;
			for (var i = 0; i < polled.Length; i++) {
				ReadSwitch(sink, numbering, polled[i]);
			}
			var first = _scanColumn * PinMameSwitchMatrix.Rows;
			for (var row = 0; row < PinMameSwitchMatrix.Rows; row++) {
				ReadSwitch(sink, numbering, first + row);
			}
			_scanColumn = (_scanColumn + 1) % PinMameSwitchMatrix.Columns;
		}

		private void ReadAllSwitches(IPinMameOutputSink sink, PinMameSwitchNumbering numbering)
		{
			if (numbering == PinMameSwitchNumbering.Unknown) {
				return;
			}
			for (var index = 0; index < PinMameSwitchMatrix.Size; index++) {
				ReadSwitch(sink, numbering, index);
			}
		}

		private void ReadSwitch(IPinMameOutputSink sink, PinMameSwitchNumbering numbering, int index)
		{
			var number = PinMameSwitchMatrix.SwitchNumber(numbering, index);
			var slot = number + SwitchOffset;
			// taken before the read, with the ring drained: what the ring took before is older than what the read sees, and
			// what it takes from here, the read's value included, is newer
			var order = ScanOrder;
			var value = _reader.ReadSwitch(number) ? 1 : 0;
			if (_feedSwitches[slot] == value) {
				return;
			}
			// PinMAME's core_setSw clears a switch's bit before it sets it again, so a read can see a closed switch open:
			// a change only counts when a second read agrees. Both reads can still land in that window when the emulation
			// thread is preempted between the two writes; only a coherent read of the matrix would rule that out, which
			// libpinmame doesn't export (PinmameGetSwitch reads one bit, without the emulation's lock).
			if ((_reader.ReadSwitch(number) ? 1 : 0) != value) {
				return;
			}
			// a read is the newest thing known about the switch, whatever the feed published last
			if (IsNewer(order, _feedSwitchOrders[slot])) {
				_feedSwitchOrders[slot] = order;
			}
			_feedSwitches[slot] = (byte)value;
			sink.OutputChanged(PinMameOutputKind.Switch, number, value);
		}

		private void PublishRead(IPinMameOutputSink sink, ref Entry read)
		{
			switch (read.Kind) {
				case ResetMarker:
					PublishLampsOff(sink);
					break;
				case (int)PinMameOutputKind.Lamp:
					PublishLamp(sink, read.Number, read.Value);
					break;
				default:
					PublishGI(sink, read.Number, read.Value);
					break;
			}
		}

		private void PublishLamp(IPinMameOutputSink sink, int number, int value)
		{
			if ((uint)number < TableSize) {
				if (_feedLamps[number] == value) {
					return;
				}
				_feedLamps[number] = value;
			}
			sink.OutputChanged(PinMameOutputKind.Lamp, number, value);
		}

		private void PublishGI(IPinMameOutputSink sink, int number, int value)
		{
			if ((uint)number < MaxGIs) {
				if (_feedGIs[number] == value) {
					return;
				}
				_feedGIs[number] = value;
			}
			sink.OutputChanged(PinMameOutputKind.GeneralIllumination, number, value);
		}

		private void PublishLampsOff(IPinMameOutputSink sink)
		{
			for (var number = 0; number < TableSize; number++) {
				PublishLamp(sink, number, 0);
			}
			for (var number = 0; number < MaxGIs; number++) {
				PublishGI(sink, number, 0);
			}
		}

		private void ResyncLamps(IPinMameOutputSink sink)
		{
			for (var number = 0; number < TableSize; number++) {
				if (_lampKnown[number]) {
					PublishLamp(sink, number, _lamps[number]);
				}
			}
			for (var number = 0; number < MaxGIs; number++) {
				PublishGI(sink, number, _gis[number]);
			}
		}

		private void Snapshot(IPinMameOutputSink sink, Session session)
		{
			for (var number = 1; number <= MaxSolenoids; number++) {
				sink.SnapshotValue(PinMameOutputKind.Solenoid, number, _feedSolenoids[number]);
			}
			var switches = session.Snapshot;
			for (var i = 0; i < switches.Length; i++) {
				sink.SnapshotValue(PinMameOutputKind.Switch, switches[i], _feedSwitches[switches[i] + SwitchOffset]);
			}
			for (var number = 0; number < TableSize; number++) {
				if (Volatile.Read(ref _lampKnown[number])) {
					sink.SnapshotValue(PinMameOutputKind.Lamp, number, _feedLamps[number]);
				}
			}
			for (var number = 0; number < MaxGIs; number++) {
				sink.SnapshotValue(PinMameOutputKind.GeneralIllumination, number, _feedGIs[number]);
			}
			for (var number = 1; number <= MaxUserMechs; number++) {
				if (_feedMechKnown[number] || Volatile.Read(ref _userMechRegistered[number])) {
					sink.SnapshotValue(PinMameOutputKind.Mech, number, _feedMechPositions[number]);
					sink.SnapshotValue(PinMameOutputKind.Mech, -number, _feedMechSpeeds[number]);
				}
			}
		}

		#endregion

		#region Lamp and GI reads

		/// <summary>
		/// Reads the lamps and GI strings on the main thread when the poll does not own the reads (no sink, or no poll for a
		/// quarter of a second), then coalesces everything read since the last call into the changes to dispatch. With a
		/// sink, what it reads waits for the next poll, which publishes it in order with the coils.
		/// </summary>
		/// <param name="lamps">Cleared and filled with the lamps whose value differs from what was dispatched.</param>
		/// <param name="gis">Cleared and filled with the GI strings whose value differs from what was dispatched.</param>
		public void ReadOnMainThread(List<PinMameOutputChange> lamps, List<PinMameOutputChange> gis)
		{
			lock (_readLock) {
				ApplyPendingReset();
				if (Volatile.Read(ref _sink) == null || _clock() - Volatile.Read(ref _lastPollTimestamp) > StalePollTicks) {
					Read();
				}
				DrainMainThreadChanges(lamps, gis);
			}
		}

		private void Read()
		{
			var feed = Volatile.Read(ref _sink) != null;
			// after the entries reserved before the read, before the ones reserved during it
			var order = CurrentOrder;
			var count = _reader.ReadChangedLamps(_readNumbers, _readValues);
			for (var i = 0; i < count; i++) {
				var number = _readNumbers[i];
				var value = _readValues[i];
				RecordMain(PinMameOutputKind.Lamp, number, value);
				if ((uint)number < TableSize) {
					_lampKnown[number] = true;
					_lamps[number] = value;
					_reportedLamps[number] = value;
				}
				if (feed) {
					RecordBacklog((int)PinMameOutputKind.Lamp, number, value, order);
				}
			}

			// the GI read is a read of its own, so its changes come after what was reserved before it
			order = CurrentOrder;
			count = _reader.ReadChangedGIs(_readNumbers, _readValues);
			for (var i = 0; i < count; i++) {
				var number = _readNumbers[i];
				var value = _readValues[i];
				RecordMain(PinMameOutputKind.GeneralIllumination, number, value);
				if ((uint)number < MaxGIs) {
					_gis[number] = value;
					_reportedGis[number] = value;
				}
				if (feed) {
					RecordBacklog((int)PinMameOutputKind.GeneralIllumination, number, value, order);
				}
			}
		}

		private void ApplyPendingReset()
		{
			if (Interlocked.Exchange(ref _resetPending, 0) == 0) {
				return;
			}
			System.Array.Clear(_lamps, 0, _lamps.Length);
			System.Array.Clear(_gis, 0, _gis.Length);
			RecordMain((PinMameOutputKind)ResetMarker, 0, 0);
			var feed = Volatile.Read(ref _sink) != null;
			var order = Volatile.Read(ref _sessionOrder);
			if (feed) {
				// what the ended game still had waiting is history; the lamps go off where the session changed
				_backlogCount = 0;
				_backlogLost = 0;
				RecordBacklog(ResetMarker, 0, 0, order);
			}
			if (!_resetReseeds) {
				return;
			}
			// a soft reset: PinMAME won't report again what it reported before and still has
			for (var number = 0; number < TableSize; number++) {
				var value = _reportedLamps[number];
				if (value != 0) {
					_lampKnown[number] = true;
					_lamps[number] = value;
					RecordMain(PinMameOutputKind.Lamp, number, value);
					if (feed) {
						RecordBacklog((int)PinMameOutputKind.Lamp, number, value, order);
					}
				}
			}
			for (var number = 0; number < MaxGIs; number++) {
				var value = _reportedGis[number];
				if (value != 0) {
					_gis[number] = value;
					RecordMain(PinMameOutputKind.GeneralIllumination, number, value);
					if (feed) {
						RecordBacklog((int)PinMameOutputKind.GeneralIllumination, number, value, order);
					}
				}
			}
		}

		private void RecordBacklog(int kind, int number, int value, int order)
		{
			if (_backlogLost > 0 || _backlogCount == FeedBacklogSize) {
				// the poll publishes the loss and resynchronises from the state table
				_backlogLost++;
				return;
			}
			ref var entry = ref _backlog[_backlogCount++];
			entry.Kind = kind;
			entry.Number = number;
			entry.Value = value;
			entry.Order = order;
		}

		private void RecordMain(PinMameOutputKind kind, int number, int value)
		{
			if (kind == (PinMameOutputKind)ResetMarker) {
				_mainReset = true;
			}
			if (_mainOverflow || _mainCount == MainRingSize) {
				_mainOverflow = true;
				return;
			}
			ref var entry = ref _mainRing[_mainCount++];
			entry.Kind = (int)kind;
			entry.Number = number;
			entry.Value = value;
		}

		private void DrainMainThreadChanges(List<PinMameOutputChange> lamps, List<PinMameOutputChange> gis)
		{
			lamps.Clear();
			gis.Clear();

			if (_mainOverflow) {
				// too much to replay: dispatch what differs from the state table
				if (_mainReset) {
					// as the reset marker does: what was dispatched before it is history
					_mainReset = false;
					System.Array.Clear(_mainLamps, 0, _mainLamps.Length);
					System.Array.Clear(_mainGIs, 0, _mainGIs.Length);
				}
				for (var number = 0; number < TableSize; number++) {
					if (_lampKnown[number] && _mainLamps[number] != _lamps[number]) {
						_mainLamps[number] = _lamps[number];
						lamps.Add(new PinMameOutputChange(number, _lamps[number]));
					}
				}
				for (var number = 0; number < MaxGIs; number++) {
					if (_mainGIs[number] != _gis[number]) {
						_mainGIs[number] = _gis[number];
						gis.Add(new PinMameOutputChange(number, _gis[number]));
					}
				}
				_mainCount = 0;
				_mainOverflow = false;
				return;
			}

			// the markers in the ring apply the resets
			_mainReset = false;
			var lampCount = 0;
			var giCount = 0;
			for (var i = 0; i < _mainCount; i++) {
				ref var entry = ref _mainRing[i];
				if (entry.Kind == ResetMarker) {
					// what was read before the reset is history; nothing is dispatched for it
					for (var j = 0; j < lampCount; j++) _lampDirty[_lampOrder[j]] = false;
					for (var j = 0; j < giCount; j++) _giDirty[_giOrder[j]] = false;
					lampCount = giCount = 0;
					lamps.Clear();
					gis.Clear();
					System.Array.Clear(_mainLamps, 0, _mainLamps.Length);
					System.Array.Clear(_mainGIs, 0, _mainGIs.Length);
					continue;
				}
				var number = entry.Number;
				if (entry.Kind == (int)PinMameOutputKind.Lamp) {
					if ((uint)number >= TableSize) {
						lamps.Add(new PinMameOutputChange(number, entry.Value));
						continue;
					}
					if (!_lampDirty[number]) {
						_lampDirty[number] = true;
						_lampOrder[lampCount++] = number;
					}
					_pendingLamps[number] = entry.Value;

				} else {
					if ((uint)number >= MaxGIs) {
						gis.Add(new PinMameOutputChange(number, entry.Value));
						continue;
					}
					if (!_giDirty[number]) {
						_giDirty[number] = true;
						_giOrder[giCount++] = number;
					}
					_pendingGIs[number] = entry.Value;
				}
			}
			_mainCount = 0;

			for (var i = 0; i < lampCount; i++) {
				var number = _lampOrder[i];
				_lampDirty[number] = false;
				if (_mainLamps[number] != _pendingLamps[number]) {
					_mainLamps[number] = _pendingLamps[number];
					lamps.Add(new PinMameOutputChange(number, _pendingLamps[number]));
				}
			}
			for (var i = 0; i < giCount; i++) {
				var number = _giOrder[i];
				_giDirty[number] = false;
				if (_mainGIs[number] != _pendingGIs[number]) {
					_mainGIs[number] = _pendingGIs[number];
					gis.Add(new PinMameOutputChange(number, _pendingGIs[number]));
				}
			}
		}

		#endregion
	}
}
