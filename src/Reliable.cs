/*
    Reliable.cs

    C# port of the reliable C library (mas-bandwidth/reliable, v1.4.7): packet
    acknowledgement, fragmentation/reassembly, and rtt/jitter/packet loss/bandwidth
    estimation over an unreliable datagram transport. It does not retransmit: it
    tells you which packets arrived; what you do about the ones that did not is
    your business.

    The wire format follows the C library (see STANDARD.md, vendored from the
    C repo). The interop gate in compat/ checks wire bytes and observable
    behavior against reliable.c at the pinned reference version.

    The API uses C# types rather than a direct transliteration:
    Span<byte> everywhere a C pointer+length was, delegates that close over state
    instead of void* contexts, construction-time config validation instead of
    debug-only asserts, and the GC instead of caller-supplied allocators. It has
    zero third-party package dependencies; malicious packet data never throws —
    hostile input fails into counters and is dropped,
    exactly like the C library; exceptions are reserved for API misuse; no unsafe
    code; zero allocation at steady state everywhere the C library is zero-alloc
    (new fragment reassemblies rent from ArrayPool, the one place C mallocs).

    Threading contract (same as C): endpoints are not thread safe — one endpoint
    per thread, or protect each endpoint with your own lock. The log level and
    writer are process-wide.

    Copyright © 2026 Más Bandwidth LLC. Licensed under AGPL-3.0 (see LICENSE);
    intended to move to MBSL when ready. The reference C implementation is
    BSD-3-Clause, © 2017-2026 Más Bandwidth LLC.
*/

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;

namespace Reliable;

// ------------------------------------------------------------------
// callbacks
// ------------------------------------------------------------------

/// <summary>
/// Called to send a packet. <paramref name="packetData"/> is a view over the
/// endpoint's internal scratch buffer: copy it if you keep it, and do not send
/// packets on the <em>same</em> endpoint from inside the callback (the scratch
/// buffer is in use). Sending on a different endpoint is fine.
/// </summary>
/// <param name="id">The endpoint id, so shared callbacks can tell endpoints apart.</param>
/// <param name="sequence">The sequence number of the packet being transmitted.</param>
/// <param name="packetData">The wire bytes to hand to your transport.</param>
public delegate void TransmitPacketCallback(ulong id, ushort sequence, ReadOnlySpan<byte> packetData);

/// <summary>
/// Called when a packet is received. Return <c>true</c> to accept and ack the
/// packet; <c>false</c> to reject it — rejected packets are not acked and may be
/// processed again if they arrive again. Acks carried by a rejected packet are
/// discarded, and a packet sent from inside this callback does not yet ack the
/// packet currently being processed.
/// </summary>
/// <param name="id">The endpoint id, so shared callbacks can tell endpoints apart.</param>
/// <param name="sequence">The sequence number of the received packet.</param>
/// <param name="packetData">The packet payload. Valid only for the duration of the call: copy it if you keep it.</param>
public delegate bool ProcessPacketCallback(ulong id, ushort sequence, ReadOnlySpan<byte> packetData);

// ------------------------------------------------------------------
// logging
// ------------------------------------------------------------------

/// <summary>Log verbosity, mirroring RELIABLE_LOG_LEVEL_*.</summary>
public enum ReliableLogLevel
{
    /// <summary>No log output (the default).</summary>
    None = 0,
    /// <summary>Errors only.</summary>
    Error = 1,
    /// <summary>Errors and informational messages.</summary>
    Info = 2,
    /// <summary>Everything, including per-packet debug output.</summary>
    Debug = 3,
}

/// <summary>
/// Process-wide log configuration, mirroring reliable_log_level /
/// reliable_set_printf_function. With <see cref="Level"/> at its default of
/// <see cref="ReliableLogLevel.None"/> logging costs nothing and allocates
/// nothing: messages are only formatted after the level check passes.
/// </summary>
public static class ReliableLog
{
    private static readonly Action<string> s_console = Console.Write;

    /// <summary>The process-wide log level. Default: <see cref="ReliableLogLevel.None"/>.</summary>
    public static ReliableLogLevel Level;

    /// <summary>Where log output goes. Null (the default) writes to the console.</summary>
    public static Action<string>? Writer;

    internal static bool ErrorEnabled => Level >= ReliableLogLevel.Error;

    internal static bool DebugEnabled => Level >= ReliableLogLevel.Debug;

    internal static void Write(string message)
    {
        (Writer ?? s_console)(message);
    }
}

// ------------------------------------------------------------------
// counters
// ------------------------------------------------------------------

/// <summary>
/// Endpoint counters, mirroring RELIABLE_ENDPOINT_COUNTER_* index for index.
/// </summary>
public enum EndpointCounter
{
    /// <summary>Packets sent (a fragmented packet counts once).</summary>
    NumPacketsSent = 0,
    /// <summary>Regular packets whose header was read off the wire (counted before stale/duplicate rejection).</summary>
    NumPacketsReceived = 1,
    /// <summary>Sent packets acked by the far end.</summary>
    NumPacketsAcked = 2,
    /// <summary>Received packets rejected as outside (behind) the receive window.</summary>
    NumPacketsStale = 3,
    /// <summary>Received packets rejected as unparseable.</summary>
    NumPacketsInvalid = 4,
    /// <summary>Sends dropped because the packet exceeded <see cref="EndpointConfig.MaxPacketSize"/>.</summary>
    NumPacketsTooLargeToSend = 5,
    /// <summary>Receives dropped because the packet exceeded <see cref="EndpointConfig.MaxPacketSize"/>.</summary>
    NumPacketsTooLargeToReceive = 6,
    /// <summary>Fragments transmitted.</summary>
    NumFragmentsSent = 7,
    /// <summary>Fragments received (counted after processing, including the fragment that completes a packet).</summary>
    NumFragmentsReceived = 8,
    /// <summary>Fragments rejected (unparseable header, count mismatch, or stale reassembly).</summary>
    NumFragmentsInvalid = 9,
    /// <summary>Received packets rejected as duplicates of already-accepted packets.</summary>
    NumPacketsDuplicate = 10,
}

// ------------------------------------------------------------------
// config
// ------------------------------------------------------------------

/// <summary>
/// Endpoint configuration, mirroring reliable_config_t. The defaults are the C
/// library's reliable_default_config: sensible for a client/server game
/// exchanging packets at 60HZ. The endpoint copies the configuration at
/// construction; later changes to a config object have no effect. Both peers
/// must agree on <see cref="FragmentSize"/> and use compatible
/// <see cref="MaxFragments"/> values. <see cref="SentPacketsBufferSize"/> and
/// <see cref="ReceivedPacketsBufferSize"/> must be at least 4 for bandwidth
/// statistics: the sample count is half the buffer size and needs two distinct
/// packet times. A <see cref="SentPacketsBufferSize"/> of 1 also gives a zero
/// packet loss estimate, because there are no sent samples.
/// </summary>
public sealed class EndpointConfig
{
    /// <summary>Name of the endpoint, used in log output.</summary>
    public string Name = "endpoint";

    /// <summary>Id of the endpoint, passed to callbacks so shared callbacks can tell endpoints apart.</summary>
    public ulong Id;

    /// <summary>Maximum packet size that can be sent or received (bytes).</summary>
    public int MaxPacketSize = 16 * 1024;

    /// <summary>Packets larger than this many bytes are sent as fragments.</summary>
    public int FragmentAbove = 1024;

    /// <summary>Maximum number of fragments per-packet. 256 max. Must cover MaxPacketSize / FragmentSize. Both peers must use compatible values.</summary>
    public int MaxFragments = 16;

    /// <summary>Size of each fragment (bytes). Both peers must agree on this value.</summary>
    public int FragmentSize = 1024;

    /// <summary>Maximum number of acks buffered between calls to <see cref="Endpoint.ClearAcks"/>.</summary>
    public int AckBufferSize = 256;

    /// <summary>Number of sent packets tracked for acks, packet loss and bandwidth stats.</summary>
    public int SentPacketsBufferSize = 256;

    /// <summary>Number of received packets tracked. Also the window for stale and duplicate packet rejection.</summary>
    public int ReceivedPacketsBufferSize = 256;

    /// <summary>Number of packets that can be under reassembly from fragments at the same time.</summary>
    public int FragmentReassemblyBufferSize = 64;

    /// <summary>
    /// Byte budget for unfinished fragment reassemblies. Before a first fragment
    /// allocates, the receive path totals the bytes held by live reassemblies and
    /// refuses a fragment whose buffer would push the total past the budget. 0 =
    /// unbounded (the default, and the C library's behaviour).
    /// </summary>
    public int FragmentReassemblyByteBudget;

    /// <summary>Exponential smoothing factor for the rtt moving average.</summary>
    public float RttSmoothingFactor = 0.0025f;

    /// <summary>Number of rtt samples kept for min/max/avg rtt and jitter.</summary>
    public int RttHistorySize = 512;

    /// <summary>Exponential smoothing factor for packet loss.</summary>
    public float PacketLossSmoothingFactor = 0.1f;

    /// <summary>Exponential smoothing factor for bandwidth.</summary>
    public float BandwidthSmoothingFactor = 0.1f;

    /// <summary>Assumed network header overhead per-packet, used only for bandwidth stats. 28 = IPv4 + UDP.</summary>
    public int PacketHeaderSize = 28;

    /// <summary>Called to send a packet. Required.</summary>
    public TransmitPacketCallback? TransmitPacket;

    /// <summary>Called when a packet is received. Required.</summary>
    public ProcessPacketCallback? ProcessPacket;
}

// ------------------------------------------------------------------
// sequence arithmetic
// ------------------------------------------------------------------

internal static class Seq
{
    // reliable_sequence_greater_than: 16 bit wrapping comparison. every sequence
    // comparison in the library goes through this; never compare as plain ints.
    internal static bool GreaterThan(ushort s1, ushort s2)
    {
        return ((s1 > s2) && (s1 - s2 <= 32768)) ||
               ((s1 < s2) && (s2 - s1 > 32768));
    }

    internal static bool LessThan(ushort s1, ushort s2)
    {
        return GreaterThan(s2, s1);
    }
}

// ------------------------------------------------------------------
// sequence buffer
// ------------------------------------------------------------------

/*
    reliable_sequence_buffer_t: a rolling ring of entries indexed by 16 bit
    sequence number, entry i occupied iff entrySequence[i % n] == i. 0xFFFFFFFF
    (never a valid 16 bit sequence) marks an empty slot. The C stores entries as
    raw bytes with a stride; here the entry type is a struct type parameter.

    Cleanup callbacks receive the slot index (the C passes the entry pointer);
    only the fragment reassembly buffer uses them, to return pooled buffers.
*/
internal sealed class SequenceBuffer<T> where T : struct
{
    internal const uint EmptySentinel = 0xFFFFFFFF;

    private readonly uint[] _entrySequence;
    private readonly T[] _entries;

    internal ushort Sequence;

    internal SequenceBuffer(int numEntries)
    {
        Debug.Assert(numEntries > 0);

        // the slot index is sequence % num_entries over a 16-bit sequence, which stays
        // continuous across the 65535 -> 0 wrap only when num_entries divides 65536, so
        // round up to the next power of two (as reliable_sequence_buffer_create does).
        numEntries = (int)BitOperations.RoundUpToPowerOf2((uint)numEntries);

        _entrySequence = new uint[numEntries];
        _entries = new T[numEntries];
        Array.Fill(_entrySequence, EmptySentinel);
    }

    internal int NumEntries => _entrySequence.Length;

    internal ref T EntryAt(int index) => ref _entries[index];

    internal void Reset()
    {
        Sequence = 0;
        Array.Fill(_entrySequence, EmptySentinel);
    }

    // reliable_sequence_buffer_remove_entries. note the C iterates with the
    // *unwrapped* int sequence (finish += 65536) and indexes with its modulo;
    // ported verbatim, including calling cleanup on every slot in range whether
    // occupied or not (the cleanup itself no-ops on empty slots).
    internal void RemoveEntries(int startSequence, int finishSequence, Action<int>? cleanup)
    {
        if (finishSequence < startSequence)
        {
            finishSequence += 65536;
        }
        if (finishSequence - startSequence < NumEntries)
        {
            for (int sequence = startSequence; sequence <= finishSequence; ++sequence)
            {
                cleanup?.Invoke(sequence % NumEntries);
                _entrySequence[sequence % NumEntries] = EmptySentinel;
            }
        }
        else
        {
            for (int i = 0; i < NumEntries; ++i)
            {
                cleanup?.Invoke(i);
                _entrySequence[i] = EmptySentinel;
            }
        }
    }

    // reliable_sequence_buffer_test_insert: false = would be rejected as stale.
    internal bool TestInsert(ushort sequence)
    {
        return !Seq.LessThan(sequence, unchecked((ushort)(Sequence - (ushort)NumEntries)));
    }

    // reliable_sequence_buffer_insert: returns the slot index, or -1 if stale.
    internal int Insert(ushort sequence)
    {
        if (Seq.LessThan(sequence, unchecked((ushort)(Sequence - (ushort)NumEntries))))
        {
            return -1;
        }
        if (Seq.GreaterThan(unchecked((ushort)(sequence + 1)), Sequence))
        {
            RemoveEntries(Sequence, sequence, null);
            Sequence = unchecked((ushort)(sequence + 1));
        }
        int index = sequence % NumEntries;
        _entrySequence[index] = sequence;
        return index;
    }

    // reliable_sequence_buffer_advance
    internal void Advance(ushort sequence)
    {
        if (Seq.GreaterThan(unchecked((ushort)(sequence + 1)), Sequence))
        {
            RemoveEntries(Sequence, sequence, null);
            Sequence = unchecked((ushort)(sequence + 1));
        }
    }

    // reliable_sequence_buffer_insert_with_cleanup. note the branch order differs
    // from Insert (advance checked first, stale second) — that is the C.
    internal int InsertWithCleanup(ushort sequence, Action<int> cleanup)
    {
        if (Seq.GreaterThan(unchecked((ushort)(sequence + 1)), Sequence))
        {
            RemoveEntries(Sequence, sequence, cleanup);
            Sequence = unchecked((ushort)(sequence + 1));
        }
        else if (Seq.LessThan(sequence, unchecked((ushort)(Sequence - (ushort)NumEntries))))
        {
            return -1;
        }
        int index = sequence % NumEntries;
        if (_entrySequence[index] != EmptySentinel)
        {
            cleanup(index);
        }
        _entrySequence[index] = sequence;
        return index;
    }

    // reliable_sequence_buffer_advance_with_cleanup
    internal void AdvanceWithCleanup(ushort sequence, Action<int> cleanup)
    {
        if (Seq.GreaterThan(unchecked((ushort)(sequence + 1)), Sequence))
        {
            RemoveEntries(Sequence, sequence, cleanup);
            Sequence = unchecked((ushort)(sequence + 1));
        }
    }

    // reliable_sequence_buffer_remove_with_cleanup
    internal void RemoveWithCleanup(ushort sequence, Action<int> cleanup)
    {
        int index = sequence % NumEntries;
        if (_entrySequence[index] != EmptySentinel)
        {
            _entrySequence[index] = EmptySentinel;
            cleanup(index);
        }
    }

    internal bool Exists(ushort sequence)
    {
        return _entrySequence[sequence % NumEntries] == sequence;
    }

    // reliable_sequence_buffer_find: slot index, or -1 if that sequence is not present.
    internal int Find(ushort sequence)
    {
        int index = sequence % NumEntries;
        return _entrySequence[index] == sequence ? index : -1;
    }

    // reliable_sequence_buffer_at_index: true = slot occupied (by any sequence).
    internal bool OccupiedAtIndex(int index)
    {
        return _entrySequence[index] != EmptySentinel;
    }

    // reliable_sequence_buffer_generate_ack_bits
    internal void GenerateAckBits(out ushort ack, out uint ackBits)
    {
        ack = unchecked((ushort)(Sequence - 1));
        ackBits = 0;
        uint mask = 1;
        for (int i = 0; i < 32; ++i)
        {
            ushort sequence = unchecked((ushort)(ack - (ushort)i));
            if (Exists(sequence))
            {
                ackBits |= mask;
            }
            mask <<= 1;
        }
    }
}

// ------------------------------------------------------------------
// wire codecs
// ------------------------------------------------------------------

/*
    The packet header and fragment header codecs, byte-identical to
    reliable_write_packet_header / reliable_read_packet_header /
    reliable_read_fragment_header. All multi-byte integers little-endian,
    explicitly (no endian detection: BinaryPrimitives is LE by construction here).

    Read functions return the number of bytes consumed, or -1 to reject —
    rejection is the only failure mode; nothing on this path throws, no matter
    how hostile the bytes.
*/
internal static class Wire
{
    internal const int MaxPacketHeaderBytes = 9;   // RELIABLE_MAX_PACKET_HEADER_BYTES
    internal const int FragmentHeaderBytes = 5;    // RELIABLE_FRAGMENT_HEADER_BYTES

    internal static int WritePacketHeader(Span<byte> packetData, ushort sequence, ushort ack, uint ackBits)
    {
        int p = 0;

        byte prefixByte = 0;

        if ((ackBits & 0x000000FFu) != 0x000000FFu)
        {
            prefixByte |= 1 << 1;
        }

        if ((ackBits & 0x0000FF00u) != 0x0000FF00u)
        {
            prefixByte |= 1 << 2;
        }

        if ((ackBits & 0x00FF0000u) != 0x00FF0000u)
        {
            prefixByte |= 1 << 3;
        }

        if ((ackBits & 0xFF000000u) != 0xFF000000u)
        {
            prefixByte |= 1 << 4;
        }

        int sequenceDifference = sequence - ack;
        if (sequenceDifference < 0)
        {
            sequenceDifference += 65536;
        }
        if (sequenceDifference <= 255)
        {
            prefixByte |= 1 << 5;
        }

        packetData[p++] = prefixByte;

        BinaryPrimitives.WriteUInt16LittleEndian(packetData.Slice(p), sequence);
        p += 2;

        if (sequenceDifference <= 255)
        {
            packetData[p++] = (byte)sequenceDifference;
        }
        else
        {
            BinaryPrimitives.WriteUInt16LittleEndian(packetData.Slice(p), ack);
            p += 2;
        }

        if ((ackBits & 0x000000FFu) != 0x000000FFu)
        {
            packetData[p++] = (byte)(ackBits & 0x000000FFu);
        }

        if ((ackBits & 0x0000FF00u) != 0x0000FF00u)
        {
            packetData[p++] = (byte)((ackBits & 0x0000FF00u) >> 8);
        }

        if ((ackBits & 0x00FF0000u) != 0x00FF0000u)
        {
            packetData[p++] = (byte)((ackBits & 0x00FF0000u) >> 16);
        }

        if ((ackBits & 0xFF000000u) != 0xFF000000u)
        {
            packetData[p++] = (byte)((ackBits & 0xFF000000u) >> 24);
        }

        Debug.Assert(p <= MaxPacketHeaderBytes);

        return p;
    }

    internal static int ReadPacketHeader(string name, ReadOnlySpan<byte> packetData, out ushort sequence, out ushort ack, out uint ackBits)
    {
        sequence = 0;
        ack = 0;
        ackBits = 0;

        int packetBytes = packetData.Length;

        if (packetBytes < 3)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] packet too small for packet header (1)\n");
            return -1;
        }

        int p = 0;

        byte prefixByte = packetData[p++];

        if ((prefixByte & 1) != 0)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] prefix byte does not indicate a regular packet\n");
            return -1;
        }

        sequence = BinaryPrimitives.ReadUInt16LittleEndian(packetData.Slice(p));
        p += 2;

        if ((prefixByte & (1 << 5)) != 0)
        {
            if (packetBytes < 3 + 1)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] packet too small for packet header (2)\n");
                return -1;
            }
            byte sequenceDifference = packetData[p++];
            ack = unchecked((ushort)(sequence - sequenceDifference));
        }
        else
        {
            if (packetBytes < 3 + 2)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] packet too small for packet header (3)\n");
                return -1;
            }
            ack = BinaryPrimitives.ReadUInt16LittleEndian(packetData.Slice(p));
            p += 2;
        }

        int expectedBytes = 0;
        for (int i = 1; i <= 4; ++i)
        {
            if ((prefixByte & (1 << i)) != 0)
            {
                expectedBytes++;
            }
        }
        if (packetBytes < p + expectedBytes)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] packet too small for packet header (4)\n");
            return -1;
        }

        ackBits = 0xFFFFFFFF;

        if ((prefixByte & (1 << 1)) != 0)
        {
            ackBits &= 0xFFFFFF00;
            ackBits |= packetData[p++];
        }

        if ((prefixByte & (1 << 2)) != 0)
        {
            ackBits &= 0xFFFF00FF;
            ackBits |= (uint)packetData[p++] << 8;
        }

        if ((prefixByte & (1 << 3)) != 0)
        {
            ackBits &= 0xFF00FFFF;
            ackBits |= (uint)packetData[p++] << 16;
        }

        if ((prefixByte & (1 << 4)) != 0)
        {
            ackBits &= 0x00FFFFFF;
            ackBits |= (uint)packetData[p++] << 24;
        }

        return p;
    }

    internal static int ReadFragmentHeader(
        string name,
        ReadOnlySpan<byte> packetData,
        int maxFragments,
        int fragmentSize,
        out int fragmentId,
        out int numFragments,
        out int fragmentBytes,
        out ushort sequence,
        out ushort ack,
        out uint ackBits)
    {
        fragmentId = 0;
        numFragments = 0;
        fragmentBytes = 0;
        sequence = 0;
        ack = 0;
        ackBits = 0;

        int packetBytes = packetData.Length;

        if (packetBytes < FragmentHeaderBytes)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] packet is too small to read fragment header\n");
            return -1;
        }

        int p = 0;

        byte prefixByte = packetData[p++];
        if (prefixByte != 1)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] prefix byte is not a fragment\n");
            return -1;
        }

        sequence = BinaryPrimitives.ReadUInt16LittleEndian(packetData.Slice(p));
        p += 2;
        fragmentId = packetData[p++];
        numFragments = packetData[p++] + 1;

        if (numFragments > maxFragments)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] num fragments {numFragments} outside of range of max fragments {maxFragments}\n");
            return -1;
        }

        if (fragmentId >= numFragments)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] fragment id {fragmentId} outside of range of num fragments {numFragments}\n");
            return -1;
        }

        fragmentBytes = packetBytes - FragmentHeaderBytes;

        if (fragmentId == 0)
        {
            int packetHeaderBytes = ReadPacketHeader(
                name,
                packetData.Slice(FragmentHeaderBytes),
                out ushort packetSequence,
                out ushort packetAck,
                out uint packetAckBits);

            if (packetHeaderBytes < 0)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] bad packet header in fragment\n");
                return -1;
            }

            if (packetSequence != sequence)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] bad packet sequence in fragment. expected {sequence}, got {packetSequence}\n");
                return -1;
            }

            // the packet header is re-encoded canonically during reassembly, so a
            // non-canonical header would shift where the fragment payload lands.
            // reject it here instead.

            Span<byte> canonicalHeader = stackalloc byte[MaxPacketHeaderBytes];
            int canonicalHeaderBytes = WritePacketHeader(canonicalHeader, packetSequence, packetAck, packetAckBits);
            if (canonicalHeaderBytes != packetHeaderBytes ||
                !canonicalHeader.Slice(0, canonicalHeaderBytes).SequenceEqual(packetData.Slice(FragmentHeaderBytes, canonicalHeaderBytes)))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] non-canonical packet header in fragment\n");
                return -1;
            }

            fragmentBytes = packetBytes - packetHeaderBytes - FragmentHeaderBytes;
            ack = packetAck;
            ackBits = packetAckBits;
        }

        if (fragmentBytes > fragmentSize)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] fragment bytes {fragmentBytes} > fragment size {fragmentSize}\n");
            return -1;
        }

        if (fragmentId != numFragments - 1 && fragmentBytes != fragmentSize)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{name}] fragment {fragmentId} is {fragmentBytes} bytes, which is not the expected fragment size {fragmentSize}\n");
            return -1;
        }

        return p;
    }
}

// ------------------------------------------------------------------
// endpoint
// ------------------------------------------------------------------

/// <summary>
/// A reliability endpoint, mirroring reliable_endpoint_t. One endpoint per
/// connection: a client has one, a server has one per client slot. Feed
/// <see cref="ReceivePacket"/> every datagram from your socket; call
/// <see cref="SendPacket"/> to send; call <see cref="Update"/> once per frame
/// with the current time; read <see cref="GetAcks"/> and call
/// <see cref="ClearAcks"/> once per frame. Endpoints are not thread safe.
/// </summary>
public sealed class Endpoint
{
    private const int NumCountersInternal = 11;

    internal struct SentPacketData
    {
        public double Time;
        public uint PacketBytes;   // reliable_sent_packet_data_t packs this into 31 bits + a 1 bit
        public bool Acked;         // acked flag; the packing has no wire relevance so plain fields here
    }

    internal struct ReceivedPacketData
    {
        public double Time;
        public uint PacketBytes;
    }

    // 256 received-fragment flags without a per-entry array: the C's
    // uint8_t fragment_received[256] as four inline bit words.
    internal struct FragmentReceivedBits
    {
        private ulong _b0, _b1, _b2, _b3;

        public readonly bool Get(int index)
        {
            ulong word = (index >> 6) switch { 0 => _b0, 1 => _b1, 2 => _b2, _ => _b3 };
            return (word & (1ul << (index & 63))) != 0;
        }

        public void Set(int index)
        {
            ulong bit = 1ul << (index & 63);
            switch (index >> 6)
            {
                case 0: _b0 |= bit; break;
                case 1: _b1 |= bit; break;
                case 2: _b2 |= bit; break;
                default: _b3 |= bit; break;
            }
        }

        public void Clear()
        {
            _b0 = 0; _b1 = 0; _b2 = 0; _b3 = 0;
        }
    }

    internal struct FragmentReassemblyData
    {
        public int NumFragmentsReceived;
        public int NumFragmentsTotal;
        public byte[]? PacketData;      // rented from ArrayPool; null = no reassembly in this slot
        public int PacketBufferSize;    // the requested buffer size, for the byte budget
        public int PacketBytes;
        public int PacketHeaderBytes;
        public FragmentReceivedBits FragmentReceived;
    }

    // config, defensively copied at construction (the C copies the struct)
    private readonly string _name;
    private readonly ulong _id;
    private readonly int _maxPacketSize;
    private readonly int _fragmentAbove;
    private readonly int _maxFragments;
    private readonly int _fragmentSize;
    private readonly int _ackBufferSize;
    private readonly int _sentPacketsBufferSize;
    private readonly int _receivedPacketsBufferSize;
    private readonly int _fragmentReassemblyBufferSize;
    private readonly int _fragmentReassemblyByteBudget;
    private readonly float _rttSmoothingFactor;
    private readonly int _rttHistorySize;
    private readonly float _packetLossSmoothingFactor;
    private readonly float _bandwidthSmoothingFactor;
    private readonly int _packetHeaderSize;
    private readonly TransmitPacketCallback _transmitPacket;
    private readonly ProcessPacketCallback _processPacket;

    private double _time;
    private float _rtt;
    private float _rttMin;
    private float _rttMax;
    private float _rttAvg;
    private float _jitterAvgVsMinRtt;
    private float _jitterMaxVsMinRtt;
    private float _jitterStddevVsAvgRtt;
    private float _packetLoss;
    private float _sentBandwidthKbps;
    private float _receivedBandwidthKbps;
    private float _ackedBandwidthKbps;
    private int _numAcks;
    private readonly ushort[] _acks;
    private ushort _sequence;
    private readonly float[] _rttHistoryBuffer;
    private readonly byte[] _transmitBuffer;
    private readonly SequenceBuffer<SentPacketData> _sentPackets;
    private readonly SequenceBuffer<ReceivedPacketData> _receivedPackets;
    private readonly SequenceBuffer<FragmentReassemblyData> _fragmentReassembly;
    private readonly ulong[] _counters = new ulong[NumCountersInternal];
    private readonly Action<int> _reassemblyCleanup;

    // observability hook for tests, mirroring the C suite's tracking allocator:
    // rented reassembly buffers not yet returned. must be zero when idle.
    internal int OutstandingReassemblyBuffers;

    // the bytes those live reassemblies claim against the byte budget, derived
    // from the live entries. the C library has no byte budget.
    internal int OutstandingReassemblyBytes
    {
        get
        {
            long total = 0;
            for (int i = 0; i < _fragmentReassembly.NumEntries; ++i)
            {
                ref FragmentReassemblyData reassembly = ref _fragmentReassembly.EntryAt(i);
                if (reassembly.PacketData != null)
                {
                    total += reassembly.PacketBufferSize;
                }
            }
            return (int)total;
        }
    }

    /// <summary>
    /// Creates an endpoint. The configuration is validated here — the C library's
    /// debug-only asserts are construction-time exceptions in C# — and copied, so
    /// later changes to <paramref name="config"/> have no effect.
    /// </summary>
    /// <param name="config">The endpoint configuration.</param>
    /// <param name="time">The current time in seconds.</param>
    /// <exception cref="ArgumentNullException">A required field is null.</exception>
    /// <exception cref="ArgumentException">A configuration value is out of range.</exception>
    public Endpoint(EndpointConfig config, double time)
    {
        if (config == null) throw new ArgumentNullException(nameof(config));
        if (config.Name == null) throw new ArgumentException("config.Name must not be null", nameof(config));
        if (float.IsNaN(config.RttSmoothingFactor) || config.RttSmoothingFactor < 0.0f || config.RttSmoothingFactor > 1.0f)
            throw new ArgumentOutOfRangeException(nameof(config), config.RttSmoothingFactor, "config.RttSmoothingFactor must be in [0,1]");
        if (float.IsNaN(config.PacketLossSmoothingFactor) || config.PacketLossSmoothingFactor < 0.0f || config.PacketLossSmoothingFactor > 1.0f)
            throw new ArgumentOutOfRangeException(nameof(config), config.PacketLossSmoothingFactor, "config.PacketLossSmoothingFactor must be in [0,1]");
        if (float.IsNaN(config.BandwidthSmoothingFactor) || config.BandwidthSmoothingFactor < 0.0f || config.BandwidthSmoothingFactor > 1.0f)
            throw new ArgumentOutOfRangeException(nameof(config), config.BandwidthSmoothingFactor, "config.BandwidthSmoothingFactor must be in [0,1]");
        if (config.MaxPacketSize <= 0) throw new ArgumentException("config.MaxPacketSize must be positive", nameof(config));
        if (config.FragmentAbove <= 0) throw new ArgumentException("config.FragmentAbove must be positive", nameof(config));
        if (config.MaxFragments <= 0 || config.MaxFragments > 256) throw new ArgumentException("config.MaxFragments must be in [1,256]", nameof(config));
        if (config.FragmentSize <= 0) throw new ArgumentException("config.FragmentSize must be positive", nameof(config));
        if (config.AckBufferSize <= 0) throw new ArgumentException("config.AckBufferSize must be positive", nameof(config));
        if (!IsValidSequenceBufferSize(config.SentPacketsBufferSize)) throw new ArgumentException("config.SentPacketsBufferSize must be in [1,16384]", nameof(config));
        if (!IsValidSequenceBufferSize(config.ReceivedPacketsBufferSize)) throw new ArgumentException("config.ReceivedPacketsBufferSize must be in [1,16384]", nameof(config));
        if (!IsValidSequenceBufferSize(config.FragmentReassemblyBufferSize)) throw new ArgumentException("config.FragmentReassemblyBufferSize must be in [1,16384]", nameof(config));
        if (config.FragmentReassemblyByteBudget < 0) throw new ArgumentException("config.FragmentReassemblyByteBudget must not be negative", nameof(config));
        if (config.RttHistorySize <= 0) throw new ArgumentException("config.RttHistorySize must be positive", nameof(config));
        if (config.TransmitPacket == null) throw new ArgumentNullException(nameof(config), "config.TransmitPacket is required");
        if (config.ProcessPacket == null) throw new ArgumentNullException(nameof(config), "config.ProcessPacket is required");

        if (config.FragmentAbove > config.MaxPacketSize) throw new ArgumentException("config.FragmentAbove must not exceed config.MaxPacketSize", nameof(config));

        // the C library debug-asserts num_fragments <= max_fragments on the send
        // path; the construction-time equivalent is that the largest fragmentable
        // packet must fit in MaxFragments fragments. the C applies it always, not
        // only when MaxPacketSize > FragmentAbove.
        if (config.MaxFragments <= (config.MaxPacketSize - 1) / config.FragmentSize)
        {
            throw new ArgumentException(
                $"config.MaxFragments ({config.MaxFragments}) cannot cover MaxPacketSize ({config.MaxPacketSize}) at FragmentSize ({config.FragmentSize})",
                nameof(config));
        }

        if ((long)config.MaxFragments * config.FragmentSize > int.MaxValue - Wire.MaxPacketHeaderBytes)
        {
            throw new ArgumentException("config.MaxFragments * config.FragmentSize does not fit in a packet length", nameof(config));
        }

        if (config.MaxPacketSize > int.MaxValue - Wire.MaxPacketHeaderBytes - Wire.FragmentHeaderBytes)
        {
            throw new ArgumentException("config.MaxPacketSize is too large for the receive length check", nameof(config));
        }

        if (config.FragmentSize > int.MaxValue - Wire.FragmentHeaderBytes - Wire.MaxPacketHeaderBytes)
        {
            throw new ArgumentException("config.FragmentSize is too large for a fragment buffer", nameof(config));
        }

        if (config.PacketHeaderSize < 0) throw new ArgumentException("config.PacketHeaderSize must not be negative", nameof(config));

        if ((long)config.PacketHeaderSize + config.MaxPacketSize + Wire.MaxPacketHeaderBytes + Wire.FragmentHeaderBytes > int.MaxValue)
        {
            throw new ArgumentException("config.PacketHeaderSize + config.MaxPacketSize does not fit a received packet length", nameof(config));
        }

        _name = config.Name;
        _id = config.Id;
        _maxPacketSize = config.MaxPacketSize;
        _fragmentAbove = config.FragmentAbove;
        _maxFragments = config.MaxFragments;
        _fragmentSize = config.FragmentSize;
        _ackBufferSize = config.AckBufferSize;
        _sentPacketsBufferSize = config.SentPacketsBufferSize;
        _receivedPacketsBufferSize = config.ReceivedPacketsBufferSize;
        _fragmentReassemblyBufferSize = config.FragmentReassemblyBufferSize;
        _fragmentReassemblyByteBudget = config.FragmentReassemblyByteBudget;
        _rttSmoothingFactor = config.RttSmoothingFactor;
        _rttHistorySize = config.RttHistorySize;
        _packetLossSmoothingFactor = config.PacketLossSmoothingFactor;
        _bandwidthSmoothingFactor = config.BandwidthSmoothingFactor;
        _packetHeaderSize = config.PacketHeaderSize;
        _transmitPacket = config.TransmitPacket;
        _processPacket = config.ProcessPacket;

        _time = time;

        _acks = new ushort[_ackBufferSize];
        _sentPackets = new SequenceBuffer<SentPacketData>(_sentPacketsBufferSize);
        _receivedPackets = new SequenceBuffer<ReceivedPacketData>(_receivedPacketsBufferSize);
        _fragmentReassembly = new SequenceBuffer<FragmentReassemblyData>(_fragmentReassemblyBufferSize);
        _rttHistoryBuffer = new float[_rttHistorySize];

        // scratch buffer for outgoing packets, so the send path doesn't allocate.
        // sized for whichever is larger: a regular packet or a fragment
        int transmitBufferSize = _maxPacketSize + Wire.MaxPacketHeaderBytes;
        int fragmentTransmitBufferSize = Wire.FragmentHeaderBytes + Wire.MaxPacketHeaderBytes + _fragmentSize;
        if (fragmentTransmitBufferSize > transmitBufferSize)
        {
            transmitBufferSize = fragmentTransmitBufferSize;
        }
        _transmitBuffer = new byte[transmitBufferSize];

        Array.Fill(_rttHistoryBuffer, -1.0f);

        _reassemblyCleanup = CleanupReassemblySlot;
    }

    // the three sequence buffers are indexed as `sequence % num_entries` over a
    // 16-bit sequence space: a size above half the window rejects sequence 0 on a
    // cold buffer, so sizes are capped at 16384 (as in C). SequenceBuffer rounds a
    // size up to a power of two, so it divides 65536 and does not alias at the wrap.
    private static bool IsValidSequenceBufferSize(int size)
    {
        return size >= 1 && size <= 16384;
    }

    // reliable_fragment_reassembly_data_cleanup: return the pooled buffer, if any.
    // called on every slot in a cleanup sweep, occupied or not; empty slots no-op.
    private void CleanupReassemblySlot(int index)
    {
        ref FragmentReassemblyData reassembly = ref _fragmentReassembly.EntryAt(index);
        if (reassembly.PacketData != null)
        {
            ArrayPool<byte>.Shared.Return(reassembly.PacketData);
            reassembly.PacketData = null;
            reassembly.PacketBufferSize = 0;
            OutstandingReassemblyBuffers--;
        }
    }

    /// <summary>
    /// The sequence number the next sent packet will have. Use it to map acked
    /// sequence numbers back to the contents of packets you sent.
    /// </summary>
    public ushort NextPacketSequence => _sequence;

    /// <summary>
    /// Sends a packet. The packet is handed to the transmit callback, split into
    /// fragments first if larger than <see cref="EndpointConfig.FragmentAbove"/>.
    /// Packets larger than <see cref="EndpointConfig.MaxPacketSize"/> are dropped
    /// and counted in <see cref="EndpointCounter.NumPacketsTooLargeToSend"/>.
    /// </summary>
    /// <param name="packetData">The packet payload. Must not be empty.</param>
    /// <exception cref="ArgumentException">The payload is empty.</exception>
    public void SendPacket(ReadOnlySpan<byte> packetData)
    {
        if (packetData.IsEmpty)
        {
            throw new ArgumentException("packet data must not be empty", nameof(packetData));
        }

        int packetBytes = packetData.Length;

        if (packetBytes > _maxPacketSize)
        {
            if (ReliableLog.ErrorEnabled) ReliableLog.Write($"[{_name}] packet too large to send. packet is {packetBytes} bytes, maximum is {_maxPacketSize}\n");
            _counters[(int)EndpointCounter.NumPacketsTooLargeToSend]++;
            return;
        }

        ushort sequence = unchecked(_sequence++);

        _receivedPackets.GenerateAckBits(out ushort ack, out uint ackBits);

        if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] sending packet {sequence}\n");

        int sentPacketIndex = _sentPackets.Insert(sequence);

        Debug.Assert(sentPacketIndex >= 0);

        ref SentPacketData sentPacketData = ref _sentPackets.EntryAt(sentPacketIndex);
        sentPacketData.Time = _time;
        sentPacketData.PacketBytes = (uint)(_packetHeaderSize + packetBytes);
        sentPacketData.Acked = false;

        if (packetBytes <= _fragmentAbove)
        {
            // regular packet

            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] sending packet {sequence} without fragmentation\n");

            int packetHeaderBytes = Wire.WritePacketHeader(_transmitBuffer, sequence, ack, ackBits);

            packetData.CopyTo(_transmitBuffer.AsSpan(packetHeaderBytes));

            _transmitPacket(_id, sequence, _transmitBuffer.AsSpan(0, packetHeaderBytes + packetBytes));
        }
        else
        {
            // fragmented packet

            Span<byte> packetHeader = stackalloc byte[Wire.MaxPacketHeaderBytes];
            packetHeader.Clear();

            int packetHeaderBytes = Wire.WritePacketHeader(packetHeader, sequence, ack, ackBits);

            int numFragments = (packetBytes / _fragmentSize) + ((packetBytes % _fragmentSize) != 0 ? 1 : 0);

            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] sending packet {sequence} as {numFragments} fragments\n");

            Debug.Assert(numFragments >= 1);
            Debug.Assert(numFragments <= _maxFragments);

            int q = 0;

            for (int fragmentId = 0; fragmentId < numFragments; ++fragmentId)
            {
                Span<byte> fragment = _transmitBuffer;
                int p = 0;

                fragment[p++] = 1;
                BinaryPrimitives.WriteUInt16LittleEndian(fragment.Slice(p), sequence);
                p += 2;
                fragment[p++] = (byte)fragmentId;
                fragment[p++] = (byte)(numFragments - 1);

                if (fragmentId == 0)
                {
                    packetHeader.Slice(0, packetHeaderBytes).CopyTo(fragment.Slice(p));
                    p += packetHeaderBytes;
                }

                int bytesToCopy = _fragmentSize;
                if (q + bytesToCopy > packetBytes)
                {
                    bytesToCopy = packetBytes - q;
                }

                packetData.Slice(q, bytesToCopy).CopyTo(fragment.Slice(p));

                p += bytesToCopy;
                q += bytesToCopy;

                _transmitPacket(_id, sequence, fragment.Slice(0, p));

                _counters[(int)EndpointCounter.NumFragmentsSent]++;
            }
        }

        _counters[(int)EndpointCounter.NumPacketsSent]++;
    }

    /// <summary>
    /// Call this for each packet received from your socket. Valid packets are
    /// passed to the process callback; stale, duplicate and malformed packets are
    /// dropped and counted. Hostile input never throws.
    /// </summary>
    /// <param name="packetData">The received datagram. An empty datagram is counted invalid and dropped.</param>
    public void ReceivePacket(ReadOnlySpan<byte> packetData)
    {
        if (packetData.IsEmpty)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring invalid packet. empty packet\n");
            _counters[(int)EndpointCounter.NumPacketsInvalid]++;
            return;
        }

        int packetBytes = packetData.Length;

        if (packetBytes > (long)_maxPacketSize + Wire.MaxPacketHeaderBytes + Wire.FragmentHeaderBytes)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] packet too large to receive. packet is at least {packetBytes - (Wire.MaxPacketHeaderBytes + Wire.FragmentHeaderBytes)} bytes, maximum is {_maxPacketSize}\n");
            _counters[(int)EndpointCounter.NumPacketsTooLargeToReceive]++;
            return;
        }

        byte prefixByte = packetData[0];

        if ((prefixByte & 1) == 0)
        {
            // regular packet

            _counters[(int)EndpointCounter.NumPacketsReceived]++;

            int packetHeaderBytes = Wire.ReadPacketHeader(_name, packetData, out ushort sequence, out ushort ack, out uint ackBits);
            if (packetHeaderBytes < 0)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring invalid packet. could not read packet header\n");
                _counters[(int)EndpointCounter.NumPacketsInvalid]++;
                return;
            }

            Debug.Assert(packetHeaderBytes <= packetBytes);

            int packetPayloadBytes = packetBytes - packetHeaderBytes;

            if (packetPayloadBytes > _maxPacketSize)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] packet too large to receive. packet is at {packetPayloadBytes} bytes, maximum is {_maxPacketSize}\n");
                _counters[(int)EndpointCounter.NumPacketsTooLargeToReceive]++;
                return;
            }

            if (!_receivedPackets.TestInsert(sequence))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring stale packet {sequence}\n");
                _counters[(int)EndpointCounter.NumPacketsStale]++;
                return;
            }

            if (_receivedPackets.Exists(sequence))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring duplicate packet {sequence}\n");
                _counters[(int)EndpointCounter.NumPacketsDuplicate]++;
                return;
            }

            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] processing packet {sequence}\n");

            if (_processPacket(_id, sequence, packetData.Slice(packetHeaderBytes)))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] process packet {sequence} successful\n");

                int receivedPacketIndex = _receivedPackets.Insert(sequence);

                _fragmentReassembly.AdvanceWithCleanup(sequence, _reassemblyCleanup);

                Debug.Assert(receivedPacketIndex >= 0);

                ref ReceivedPacketData receivedPacketData = ref _receivedPackets.EntryAt(receivedPacketIndex);
                receivedPacketData.Time = _time;
                receivedPacketData.PacketBytes = (uint)(_packetHeaderSize + packetBytes);

                for (int i = 0; i < 32; ++i)
                {
                    if ((ackBits & 1) != 0)
                    {
                        ushort ackSequence = unchecked((ushort)(ack - (ushort)i));

                        int sentPacketIndex = _sentPackets.Find(ackSequence);

                        if (sentPacketIndex >= 0)
                        {
                            ref SentPacketData sentPacketData = ref _sentPackets.EntryAt(sentPacketIndex);

                            if (!sentPacketData.Acked)
                            {
                                if (_numAcks < _ackBufferSize)
                                {
                                    if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] acked packet {ackSequence}\n");
                                    _acks[_numAcks++] = ackSequence;
                                    _counters[(int)EndpointCounter.NumPacketsAcked]++;
                                    sentPacketData.Acked = true;

                                    float rtt = (float)(_time - sentPacketData.Time) * 1000.0f;

                                    if (rtt < 0.0f) rtt = 0.0f;

                                    int index = ackSequence % _rttHistorySize;

                                    _rttHistoryBuffer[index] = rtt;

                                    if ((_rtt == 0.0f && rtt > 0.0f) || Math.Abs(_rtt - rtt) < 0.00001)
                                    {
                                        _rtt = rtt;
                                    }
                                    else
                                    {
                                        _rtt += (rtt - _rtt) * _rttSmoothingFactor;
                                    }
                                }
                                else
                                {
                                    if (ReliableLog.ErrorEnabled) ReliableLog.Write($"[{_name}] ack buffer is full. dropped ack for packet {ackSequence}. make sure you call ClearAcks\n");
                                }
                            }
                        }
                    }
                    ackBits >>= 1;
                }
            }
            else
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] process packet failed\n");
            }
        }
        else
        {
            // fragment packet

            int fragmentHeaderBytes = Wire.ReadFragmentHeader(
                _name,
                packetData,
                _maxFragments,
                _fragmentSize,
                out int fragmentId,
                out int numFragments,
                out int fragmentBytes,
                out ushort sequence,
                out ushort ack,
                out uint ackBits);

            if (fragmentHeaderBytes < 0)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring invalid fragment. could not read fragment header\n");
                _counters[(int)EndpointCounter.NumFragmentsInvalid]++;
                return;
            }

            if (_receivedPackets.Exists(sequence))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring fragment {fragmentId} of packet {sequence}. packet already received\n");
                return;
            }

            if (!_receivedPackets.TestInsert(sequence))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring invalid fragment. fragment {fragmentId} of packet {sequence} is stale\n");
                _counters[(int)EndpointCounter.NumFragmentsInvalid]++;
                return;
            }

            int reassemblyIndex = _fragmentReassembly.Find(sequence);

            if (reassemblyIndex < 0)
            {
                reassemblyIndex = _fragmentReassembly.InsertWithCleanup(sequence, _reassemblyCleanup);

                if (reassemblyIndex < 0)
                {
                    if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring invalid fragment. could not insert in reassembly buffer (stale)\n");
                    _counters[(int)EndpointCounter.NumFragmentsInvalid]++;
                    return;
                }

                // the received window moves when the reassembled packet is accepted, not here

                int packetBufferSize = Wire.MaxPacketHeaderBytes + numFragments * _fragmentSize + 8;

                ref FragmentReassemblyData newReassembly = ref _fragmentReassembly.EntryAt(reassemblyIndex);
                newReassembly.NumFragmentsReceived = 0;
                newReassembly.NumFragmentsTotal = numFragments;
                newReassembly.PacketData = null;
                newReassembly.PacketBufferSize = 0;
                newReassembly.PacketBytes = 0;
                newReassembly.PacketHeaderBytes = 0;
                newReassembly.FragmentReceived.Clear();

                // a first fragment whose buffer would push unfinished reassemblies past the configured
                // byte budget is refused. 0 means unbounded, the behaviour without the option.
                // checked before the rent so a refusal does not hold a buffer, and so this entry
                // is not counted in OutstandingReassemblyBytes (that sum skips a null PacketData).
                if (_fragmentReassemblyByteBudget > 0)
                {
                    long unfinishedBytes = OutstandingReassemblyBytes;

                    if (unfinishedBytes + packetBufferSize > _fragmentReassemblyByteBudget)
                    {
                        if (ReliableLog.ErrorEnabled) ReliableLog.Write($"[{_name}] ignoring fragment {fragmentId} of packet {sequence}. reassembly byte budget exceeded\n");
                        _fragmentReassembly.RemoveWithCleanup(sequence, _reassemblyCleanup);
                        _counters[(int)EndpointCounter.NumFragmentsInvalid]++;
                        return;
                    }
                }

                newReassembly.PacketData = ArrayPool<byte>.Shared.Rent(packetBufferSize);
                // the pool hands back uninitialized memory: zero the requested length
                // so a future logic error that skips storing a fragment leaks zeros
                // into the delivered packet instead of stale bytes
                Array.Clear(newReassembly.PacketData, 0, packetBufferSize);
                newReassembly.PacketBufferSize = packetBufferSize;
                OutstandingReassemblyBuffers++;
            }

            ref FragmentReassemblyData reassembly = ref _fragmentReassembly.EntryAt(reassemblyIndex);

            if (numFragments != reassembly.NumFragmentsTotal)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring invalid fragment. fragment count mismatch. expected {reassembly.NumFragmentsTotal}, got {numFragments}\n");
                _counters[(int)EndpointCounter.NumFragmentsInvalid]++;
                return;
            }

            if (reassembly.FragmentReceived.Get(fragmentId))
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] ignoring fragment {fragmentId} of packet {sequence}. fragment already received\n");
                return;
            }

            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] received fragment {fragmentId} of packet {sequence} ({reassembly.NumFragmentsReceived + 1}/{numFragments})\n");

            if (!StoreFragmentData(ref reassembly, sequence, ack, ackBits, fragmentId, _fragmentSize, packetData.Slice(fragmentHeaderBytes)))
            {
                if (ReliableLog.ErrorEnabled) ReliableLog.Write($"[{_name}] ignoring fragment {fragmentId} of packet {sequence}. could not store fragment data\n");
                _counters[(int)EndpointCounter.NumFragmentsInvalid]++;
                return;
            }

            reassembly.NumFragmentsReceived++;
            reassembly.FragmentReceived.Set(fragmentId);

            if (reassembly.NumFragmentsReceived == reassembly.NumFragmentsTotal)
            {
                if (ReliableLog.DebugEnabled) ReliableLog.Write($"[{_name}] completed reassembly of packet {sequence}\n");

                // deliver the reassembled packet through the regular path. safe to
                // recurse: the reassembly buffer's own sequence is already past this
                // sequence, so the recursion cannot clean this slot's buffer out
                // from under us (same invariant the C relies on)
                byte[] reassembledPacket = reassembly.PacketData!;
                int start = Wire.MaxPacketHeaderBytes - reassembly.PacketHeaderBytes;
                int length = reassembly.PacketHeaderBytes + reassembly.PacketBytes;

                ReceivePacket(reassembledPacket.AsSpan(start, length));

                _fragmentReassembly.RemoveWithCleanup(sequence, _reassemblyCleanup);
            }

            _counters[(int)EndpointCounter.NumFragmentsReceived]++;
        }
    }

    // reliable_store_fragment_data
    internal static bool StoreFragmentData(
        ref FragmentReassemblyData reassembly,
        ushort sequence,
        ushort ack,
        uint ackBits,
        int fragmentId,
        int fragmentSize,
        ReadOnlySpan<byte> fragmentData)
    {
        byte[] packetData = reassembly.PacketData!;
        int fragmentBytes = fragmentData.Length;

        if (fragmentId == 0)
        {
            Span<byte> packetHeader = stackalloc byte[Wire.MaxPacketHeaderBytes];
            packetHeader.Clear();

            reassembly.PacketHeaderBytes = Wire.WritePacketHeader(packetHeader, sequence, ack, ackBits);

            packetHeader.Slice(0, reassembly.PacketHeaderBytes)
                .CopyTo(packetData.AsSpan(Wire.MaxPacketHeaderBytes - reassembly.PacketHeaderBytes));

            fragmentData = fragmentData.Slice(reassembly.PacketHeaderBytes);
            fragmentBytes -= reassembly.PacketHeaderBytes;
        }

        if (fragmentId == reassembly.NumFragmentsTotal - 1)
        {
            reassembly.PacketBytes = (reassembly.NumFragmentsTotal - 1) * fragmentSize + fragmentBytes;
        }

        int offset = Wire.MaxPacketHeaderBytes + fragmentId * fragmentSize;
        int endOffset = offset + fragmentBytes;
        int maxSize = Wire.MaxPacketHeaderBytes + reassembly.NumFragmentsTotal * fragmentSize;

        if (fragmentBytes < 0 || endOffset > maxSize)
        {
            if (ReliableLog.DebugEnabled) ReliableLog.Write($"[reliable] invalid fragment size {fragmentBytes} (would write past {endOffset}/{maxSize})\n");
            return false;
        }

        fragmentData.CopyTo(packetData.AsSpan(offset));
        return true;
    }

    /// <summary>
    /// The sequence numbers of sent packets acked since the last
    /// <see cref="ClearAcks"/>. The span is a view over internal state: it is
    /// invalidated by <see cref="ClearAcks"/>, <see cref="Reset"/> and by
    /// receiving more packets.
    /// </summary>
    public ReadOnlySpan<ushort> GetAcks()
    {
        return _acks.AsSpan(0, _numAcks);
    }

    /// <summary>
    /// Clears the ack array. Call this once per-frame after processing acks. If
    /// you don't, the ack buffer fills up and new acks are dropped.
    /// </summary>
    public void ClearAcks()
    {
        _numAcks = 0;
    }

    /// <summary>
    /// Resets the endpoint to its initial state: acks, counters, sequence number,
    /// statistics and all tracking buffers are cleared, and in-progress fragment
    /// reassemblies are released.
    /// </summary>
    public void Reset()
    {
        _numAcks = 0;
        _sequence = 0;

        _rtt = 0.0f;
        _rttMin = 0.0f;
        _rttMax = 0.0f;
        _rttAvg = 0.0f;
        _jitterAvgVsMinRtt = 0.0f;
        _jitterMaxVsMinRtt = 0.0f;
        _jitterStddevVsAvgRtt = 0.0f;
        _packetLoss = 0.0f;
        _sentBandwidthKbps = 0.0f;
        _receivedBandwidthKbps = 0.0f;
        _ackedBandwidthKbps = 0.0f;

        Array.Clear(_acks);
        Array.Clear(_counters);
        Array.Fill(_rttHistoryBuffer, -1.0f);

        for (int i = 0; i < _fragmentReassembly.NumEntries; ++i)
        {
            if (_fragmentReassembly.OccupiedAtIndex(i))
            {
                CleanupReassemblySlot(i);
            }
        }

        _sentPackets.Reset();
        _receivedPackets.Reset();
        _fragmentReassembly.Reset();
    }

    /// <summary>
    /// Updates rtt, jitter, packet loss and bandwidth stats. Call once per-frame
    /// with the current time in seconds. The time must be monotonically
    /// non-decreasing, starting with the time passed to the constructor.
    /// </summary>
    public void Update(double time)
    {
        _time = time;

        // calculate min and max rtt
        {
            float minRtt = float.MaxValue;
            float maxRtt = 0.0f;
            float sumRtt = 0.0f;
            int count = 0;
            for (int i = 0; i < _rttHistorySize; i++)
            {
                float rtt = _rttHistoryBuffer[i];
                if (rtt >= 0.0f)
                {
                    if (rtt < minRtt)
                    {
                        minRtt = rtt;
                    }
                    if (rtt > maxRtt)
                    {
                        maxRtt = rtt;
                    }
                    sumRtt += rtt;
                    count++;
                }
            }
            // the sample count, not the value of min_rtt, says whether the history
            // is empty: a sentinel compared against a real rtt reports 0 for a link
            // slow enough to reach it
            if (count > 0)
            {
                _rttMin = minRtt;
                _rttMax = maxRtt;
                _rttAvg = sumRtt / count;
            }
            else
            {
                _rttMin = 0.0f;
                _rttMax = 0.0f;
                _rttAvg = 0.0f;
            }
        }

        // calculate average jitter vs. min rtt
        {
            float sum = 0.0f;
            int count = 0;
            for (int i = 0; i < _rttHistorySize; i++)
            {
                if (_rttHistoryBuffer[i] >= 0.0f)
                {
                    sum += _rttHistoryBuffer[i] - _rttMin;
                    count++;
                }
            }
            if (count > 0)
            {
                _jitterAvgVsMinRtt = sum / count;
            }
            else
            {
                _jitterAvgVsMinRtt = 0.0f;
            }
        }

        // calculate max jitter vs. min rtt
        {
            float max = 0.0f;
            for (int i = 0; i < _rttHistorySize; i++)
            {
                if (_rttHistoryBuffer[i] >= 0.0f)
                {
                    float difference = _rttHistoryBuffer[i] - _rttMin;
                    if (difference > max)
                    {
                        max = difference;
                    }
                }
            }
            _jitterMaxVsMinRtt = max;
        }

        // calculate stddev jitter vs. avg rtt
        {
            float sum = 0.0f;
            int count = 0;
            for (int i = 0; i < _rttHistorySize; i++)
            {
                if (_rttHistoryBuffer[i] >= 0.0f)
                {
                    float deviation = _rttHistoryBuffer[i] - _rttAvg;
                    sum += deviation * deviation;
                    count++;
                }
            }
            if (count > 0)
            {
                _jitterStddevVsAvgRtt = (float)Math.Pow(sum / count, 0.5);
            }
            else
            {
                _jitterStddevVsAvgRtt = 0.0f;
            }
        }

        // calculate packet loss
        {
            uint baseSequence = unchecked((uint)(_sentPackets.Sequence - _sentPacketsBufferSize + 1 + 0xFFFF));
            int numSent = 0;
            int numDropped = 0;
            int numSamples = _sentPacketsBufferSize / 2;
            for (int i = 0; i < numSamples; ++i)
            {
                ushort sequence = unchecked((ushort)(baseSequence + (uint)i));
                int sentPacketIndex = _sentPackets.Find(sequence);
                if (sentPacketIndex >= 0)
                {
                    numSent++;
                    if (!_sentPackets.EntryAt(sentPacketIndex).Acked)
                    {
                        numDropped++;
                    }
                }
            }
            if (numSent > 0)
            {
                float packetLoss = ((float)numDropped) / ((float)numSent) * 100.0f;
                if (Math.Abs(_packetLoss - packetLoss) > 0.00001)
                {
                    _packetLoss += (packetLoss - _packetLoss) * _packetLossSmoothingFactor;
                }
                else
                {
                    _packetLoss = packetLoss;
                }
            }
            else
            {
                _packetLoss = 0.0f;
            }
        }

        // calculate sent bandwidth
        {
            uint baseSequence = unchecked((uint)(_sentPackets.Sequence - _sentPacketsBufferSize + 1 + 0xFFFF));
            long bytesSent = 0;
            double startTime = double.MaxValue;
            double finishTime = 0.0;
            int numSamples = _sentPacketsBufferSize / 2;
            for (int i = 0; i < numSamples; ++i)
            {
                ushort sequence = unchecked((ushort)(baseSequence + (uint)i));
                int sentPacketIndex = _sentPackets.Find(sequence);
                if (sentPacketIndex < 0)
                {
                    continue;
                }
                ref SentPacketData sentPacketData = ref _sentPackets.EntryAt(sentPacketIndex);
                bytesSent += sentPacketData.PacketBytes;
                if (sentPacketData.Time < startTime)
                {
                    startTime = sentPacketData.Time;
                }
                if (sentPacketData.Time > finishTime)
                {
                    finishTime = sentPacketData.Time;
                }
            }
            if (startTime != double.MaxValue && finishTime > startTime)
            {
                float sentBandwidthKbps = (float)(bytesSent / (finishTime - startTime) * 8.0 / 1000.0);
                if (Math.Abs(_sentBandwidthKbps - sentBandwidthKbps) > 0.00001)
                {
                    _sentBandwidthKbps += (sentBandwidthKbps - _sentBandwidthKbps) * _bandwidthSmoothingFactor;
                }
                else
                {
                    _sentBandwidthKbps = sentBandwidthKbps;
                }
            }
        }

        // calculate received bandwidth
        {
            uint baseSequence = unchecked((uint)(_receivedPackets.Sequence - _receivedPacketsBufferSize + 1 + 0xFFFF));
            long bytesReceived = 0;
            double startTime = double.MaxValue;
            double finishTime = 0.0;
            int numSamples = _receivedPacketsBufferSize / 2;
            for (int i = 0; i < numSamples; ++i)
            {
                ushort sequence = unchecked((ushort)(baseSequence + (uint)i));
                int receivedPacketIndex = _receivedPackets.Find(sequence);
                if (receivedPacketIndex < 0)
                {
                    continue;
                }
                ref ReceivedPacketData receivedPacketData = ref _receivedPackets.EntryAt(receivedPacketIndex);
                bytesReceived += receivedPacketData.PacketBytes;
                if (receivedPacketData.Time < startTime)
                {
                    startTime = receivedPacketData.Time;
                }
                if (receivedPacketData.Time > finishTime)
                {
                    finishTime = receivedPacketData.Time;
                }
            }
            if (startTime != double.MaxValue && finishTime > startTime)
            {
                float receivedBandwidthKbps = (float)(bytesReceived / (finishTime - startTime) * 8.0 / 1000.0);
                if (Math.Abs(_receivedBandwidthKbps - receivedBandwidthKbps) > 0.00001)
                {
                    _receivedBandwidthKbps += (receivedBandwidthKbps - _receivedBandwidthKbps) * _bandwidthSmoothingFactor;
                }
                else
                {
                    _receivedBandwidthKbps = receivedBandwidthKbps;
                }
            }
        }

        // calculate acked bandwidth
        {
            uint baseSequence = unchecked((uint)(_sentPackets.Sequence - _sentPacketsBufferSize + 1 + 0xFFFF));
            long bytesSent = 0;
            double startTime = double.MaxValue;
            double finishTime = 0.0;
            int numSamples = _sentPacketsBufferSize / 2;
            for (int i = 0; i < numSamples; ++i)
            {
                ushort sequence = unchecked((ushort)(baseSequence + (uint)i));
                int sentPacketIndex = _sentPackets.Find(sequence);
                if (sentPacketIndex < 0)
                {
                    continue;
                }
                ref SentPacketData sentPacketData = ref _sentPackets.EntryAt(sentPacketIndex);
                if (!sentPacketData.Acked)
                {
                    continue;
                }
                bytesSent += sentPacketData.PacketBytes;
                if (sentPacketData.Time < startTime)
                {
                    startTime = sentPacketData.Time;
                }
                if (sentPacketData.Time > finishTime)
                {
                    finishTime = sentPacketData.Time;
                }
            }
            if (startTime != double.MaxValue && finishTime > startTime)
            {
                float ackedBandwidthKbps = (float)(bytesSent / (finishTime - startTime) * 8.0 / 1000.0);
                if (Math.Abs(_ackedBandwidthKbps - ackedBandwidthKbps) > 0.00001)
                {
                    _ackedBandwidthKbps += (ackedBandwidthKbps - _ackedBandwidthKbps) * _bandwidthSmoothingFactor;
                }
                else
                {
                    _ackedBandwidthKbps = ackedBandwidthKbps;
                }
            }
        }
    }

    /// <summary>Exponentially smoothed moving average rtt, in milliseconds.</summary>
    public float Rtt => _rtt;

    /// <summary>Minimum rtt over the rtt history window, in milliseconds.</summary>
    public float RttMin => _rttMin;

    /// <summary>Maximum rtt over the rtt history window, in milliseconds.</summary>
    public float RttMax => _rttMax;

    /// <summary>Average rtt over the rtt history window, in milliseconds.</summary>
    public float RttAvg => _rttAvg;

    /// <summary>Average jitter relative to minimum rtt, in milliseconds.</summary>
    public float JitterAvgVsMinRtt => _jitterAvgVsMinRtt;

    /// <summary>Maximum jitter relative to minimum rtt, in milliseconds.</summary>
    public float JitterMaxVsMinRtt => _jitterMaxVsMinRtt;

    /// <summary>Standard deviation of jitter relative to average rtt, in milliseconds.</summary>
    public float JitterStddevVsAvgRtt => _jitterStddevVsAvgRtt;

    /// <summary>Smoothed packet loss, as a percentage.</summary>
    public float PacketLoss => _packetLoss;

    /// <summary>
    /// Smoothed sent bandwidth, in kilobits per second. Counts
    /// <see cref="EndpointConfig.PacketHeaderSize"/> plus the payload bytes once
    /// per send, even for fragmented packets. The estimate samples packet
    /// history and does not decay to zero when traffic stops.
    /// </summary>
    public float SentBandwidthKbps => _sentBandwidthKbps;

    /// <summary>
    /// Smoothed received bandwidth, in kilobits per second. Counts
    /// <see cref="EndpointConfig.PacketHeaderSize"/> plus the accepted packet
    /// bytes, including reliable's wire header; a fragmented packet is counted
    /// once after reassembly. The estimate samples packet history and does not
    /// decay to zero when traffic stops.
    /// </summary>
    public float ReceivedBandwidthKbps => _receivedBandwidthKbps;

    /// <summary>
    /// Smoothed acked bandwidth, in kilobits per second. Counts the same bytes
    /// as <see cref="SentBandwidthKbps"/>, for acked sent packets only. The
    /// estimate samples packet history and does not decay to zero when
    /// traffic stops.
    /// </summary>
    public float AckedBandwidthKbps => _ackedBandwidthKbps;

    /// <summary>The number of counters in <see cref="Counters"/>.</summary>
    public const int NumCounters = NumCountersInternal;

    /// <summary>The endpoint counters, indexed by <see cref="EndpointCounter"/>.</summary>
    public ReadOnlySpan<ulong> Counters => _counters;

    /// <summary>Reads a single counter.</summary>
    public ulong GetCounter(EndpointCounter counter) => _counters[(int)counter];

    // internal access for the mirrored C test suite (the C tests reach into
    // endpoint->fragment_reassembly and friends)
    internal bool FragmentReassemblyExists(ushort sequence) => _fragmentReassembly.Exists(sequence);
}
