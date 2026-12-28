using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using static Shared.SharedUniverse.UniverseAuthorityWireCodec;
using static Shared.SharedUniverse.UniverseAuthorityWireLimits;

namespace Shared.SharedUniverse
{
    public static class UniverseAuthorityWireLimits
    {
        public const byte CurrentWireVersion = 1;
        public const int MaxWorldIdExclusive = 256;
        public const int MaxWorlds = 256;
        public const int MaxRockets = 256;
        public const int MaxFlightClocks = 256;
        public const int MaxMembersPerOutpost = 64;
        public const int MaxPendingInvitesPerOutpost = 64;
        public const int MaxExpeditionMembers = 64;
        public const int MaxApprovers = 64;
        public const int MaxBlockers = 64;
        public const int MaxSummaryItems = 128;
        public const int MaxOfflineFloors = 64;
        public const int MaxHostWarnings = 64;
        public const int MaxKeyBytes = 128;
        public const int MaxNameBytes = 256;
        public const int MaxMessageBytes = 1024;
    }

    public enum WireOutpostMode : byte
    {
        PublicFrontier = 0, ExclusiveOutpost = 1, CoOpOutpost = 2, Home = 3
    }

    public enum WireRocketDomainKind : byte
    {
        DockedOnWorld = 0, InFlight = 1, Retired = 2
    }

    [Flags]
    public enum WirePauseReasons : byte
    {
        None = 0,
        Manual = 1 << 0,
        AllMembersOffline = 1 << 1,
        HostLock = 1 << 2,
        SwapLock = 1 << 3,
        RollbackFence = 1 << 4,
        Loading = 1 << 5,
        Transition = 1 << 6,
        ValidMask = Manual | AllMembersOffline | HostLock | SwapLock | RollbackFence | Loading | Transition
    }

    public enum WireRocketDeltaOp : byte
    {
        Upsert = 0, Remove = 1, TransferOwnership = 2, CabinRebuilt = 3, DomainChanged = 4
    }

    public enum WireOutpostMembershipOp : byte
    {
        SnapshotSync = 0,
        InviteMember = 1,
        AcceptInvite = 2,
        DeclineInvite = 3,
        LeaveOutpost = 4,
        RemoveMember = 5,
        PromoteCoOp = 6,
        PauseWithLease = 7,
        RenewPauseLease = 8,
        ReleasePauseLease = 9,
        StatusQuery = 10
    }

    public enum WireRollbackTier : byte
    {
        None = 0, Tier1LocalWorld = 1, Tier2ClosedRocketCluster = 2, Tier3FullUniverse = 3, Blocked = 4
    }

    public enum WireRollbackCoSignDecision : byte
    {
        Pending = 0, Approve = 1, Decline = 2, Cancel = 3, HostEmergencyOverride = 4
    }

    public enum WireRollbackState : byte
    {
        Idle = 0,
        PreviewReady = 1,
        AwaitingCoSign = 2,
        Approved = 3,
        BackingUpPreSl = 4,
        Executing = 5,
        Succeeded = 6,
        Rejected = 7,
        Cancelled = 8,
        Expired = 9,
        Superseded = 10,
        Failed = 11
    }

    internal static class UniverseAuthorityWireCodec
    {
        internal static void ReadVersion(BinaryReader reader, byte expected, string label)
        {
            byte version = reader.ReadByte();
            if (version != expected)
                throw new InvalidDataException($"Unsupported {label} version: {version}.");
        }

        internal static void WriteBoundedString(BinaryWriter w, string? value, int maxBytes)
        {
            if (value == null || value.Length == 0 || maxBytes <= 0)
            {
                w.Write(0);
                return;
            }

            // Bound the temporary encoding too: each UTF-16 code unit needs at least one UTF-8 byte.
            int chars = Math.Min(value.Length, maxBytes);
            if (chars < value.Length && char.IsHighSurrogate(value[chars - 1]))
                chars--;
            byte[] bytes = Encoding.UTF8.GetBytes(value.Substring(0, chars));
            int length = Math.Min(bytes.Length, maxBytes);
            // If the first excluded byte is a continuation, omit its entire code point.
            while (length > 0 && length < bytes.Length && (bytes[length] & 0xc0) == 0x80)
                length--;
            w.Write(length);
            w.Write(bytes, 0, length);
        }

        internal static string ReadBoundedString(BinaryReader r, int maxBytes)
        {
            int byteLen = r.ReadInt32();
            if (byteLen < 0 || byteLen > maxBytes)
                throw new InvalidDataException($"Invalid UTF-8 length: {byteLen} (limit {maxBytes}).");
            if (byteLen == 0)
                return string.Empty;
            byte[] bytes = r.ReadBytes(byteLen);
            if (bytes.Length != byteLen)
                throw new EndOfStreamException();
            return Encoding.UTF8.GetString(bytes);
        }

        internal static int ReadCount(BinaryReader r, int max, string label)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > max)
                throw new InvalidDataException($"Invalid {label}: {count} (limit {max}).");
            return count;
        }

        internal static double ReadFiniteDouble(BinaryReader r, string label, bool allowNegative = false)
        {
            double value = r.ReadDouble();
            if (double.IsNaN(value) || double.IsInfinity(value) || (!allowNegative && value < 0))
                throw new InvalidDataException($"Invalid {label}: {value}.");
            return value;
        }

        internal static int ReadWorldId(BinaryReader r, bool allowUnset, string label)
        {
            int id = r.ReadInt32();
            if (id < (allowUnset ? -1 : 0) || id >= MaxWorldIdExclusive)
                throw new InvalidDataException($"Invalid {label}: {id}.");
            return id;
        }

        // All non-flag enums in this format are contiguous, starting at zero.
        internal static byte ReadEnumByte(BinaryReader r, byte max, string label)
        {
            byte value = r.ReadByte();
            if (value > max)
                throw new InvalidDataException($"Invalid {label}: {value}.");
            return value;
        }

        internal static WirePauseReasons ReadPauseReasons(BinaryReader reader)
        {
            var reasons = (WirePauseReasons)reader.ReadByte();
            if ((reasons & ~WirePauseReasons.ValidMask) != 0)
                throw new InvalidDataException($"Unknown pause flags: {(byte)reasons}.");
            return reasons;
        }

        internal static void WriteStringList(BinaryWriter w, IList<string>? items, int maxCount, int maxItemBytes)
        {
            int count = Math.Min(items?.Count ?? 0, maxCount);
            w.Write(count);
            for (int i = 0; i < count; i++)
                WriteBoundedString(w, items![i], maxItemBytes);
        }

        internal static List<string> ReadStringList(BinaryReader r, int maxCount, int maxItemBytes, string label)
        {
            int count = ReadCount(r, maxCount, label);
            var items = new List<string>(count);
            for (int i = 0; i < count; i++)
                items.Add(ReadBoundedString(r, maxItemBytes));
            return items;
        }

        internal static void WriteEntries<T>(BinaryWriter writer, IList<T>? entries, int max,
            System.Action<BinaryWriter, T> write)
        {
            int count = Math.Min(entries?.Count ?? 0, max);
            writer.Write(count);
            for (int i = 0; i < count; i++)
                write(writer, entries![i]);
        }

        internal static List<T> ReadEntries<T>(BinaryReader reader, int max, string label, Func<BinaryReader, T> read)
        {
            int count = ReadCount(reader, max, label);
            var entries = new List<T>(count);
            for (int i = 0; i < count; i++)
                entries.Add(read(reader));
            return entries;
        }
    }

    public sealed class WireWorldAuthorityEntry
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public int WorldId = -1;
        public string WorldKey = string.Empty;
        public WireOutpostMode Mode = WireOutpostMode.PublicFrontier;
        public string PrimaryOwnerKey = string.Empty;
        public List<string> MemberPlayerKeys = new List<string>();
        public List<string> PendingInviteKeys = new List<string>();
        public long MembershipRevision;
        public int Epoch;
        public WirePauseReasons PauseReasons = WirePauseReasons.None;
        public bool FirstReconnectManualTransition;
        public string ManualPauseActorKey = string.Empty;
        public long ManualPauseLeaseExpiresUtcTicks;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(WorldId);
            WriteBoundedString(writer, WorldKey, MaxKeyBytes);
            writer.Write((byte)Mode);
            WriteBoundedString(writer, PrimaryOwnerKey, MaxKeyBytes);
            WriteStringList(writer, MemberPlayerKeys, MaxMembersPerOutpost, MaxKeyBytes);
            WriteStringList(writer, PendingInviteKeys, MaxPendingInvitesPerOutpost, MaxKeyBytes);
            writer.Write(MembershipRevision);
            writer.Write(Epoch);
            writer.Write((byte)PauseReasons);
            writer.Write(FirstReconnectManualTransition);
            WriteBoundedString(writer, ManualPauseActorKey, MaxKeyBytes);
            writer.Write(ManualPauseLeaseExpiresUtcTicks);
        }

        public static WireWorldAuthorityEntry Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(WireWorldAuthorityEntry));
            return new WireWorldAuthorityEntry
            {
                WorldId = ReadWorldId(reader, allowUnset: false, nameof(WorldId)),
                WorldKey = ReadBoundedString(reader, MaxKeyBytes),
                Mode = (WireOutpostMode)ReadEnumByte(reader, (byte)WireOutpostMode.Home, nameof(Mode)),
                PrimaryOwnerKey = ReadBoundedString(reader, MaxKeyBytes),
                MemberPlayerKeys = ReadStringList(reader, MaxMembersPerOutpost, MaxKeyBytes, nameof(MemberPlayerKeys)),
                PendingInviteKeys = ReadStringList(reader, MaxPendingInvitesPerOutpost, MaxKeyBytes, nameof(PendingInviteKeys)),
                MembershipRevision = reader.ReadInt64(),
                Epoch = reader.ReadInt32(),
                PauseReasons = ReadPauseReasons(reader),
                FirstReconnectManualTransition = reader.ReadBoolean(),
                ManualPauseActorKey = ReadBoundedString(reader, MaxKeyBytes),
                ManualPauseLeaseExpiresUtcTicks = reader.ReadInt64()
            };
        }
    }

    public sealed class WireRocketIdentityEntry
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public string RocketGuid = string.Empty;
        public int CraftNetId;
        public int CabinWorldId = -1;
        public int CabinGeneration;
        public string OriginWorldKey = string.Empty;
        public string OwnerPlayerKey = string.Empty;
        public long OwnershipRevision;
        public WireRocketDomainKind DomainKind = WireRocketDomainKind.DockedOnWorld;
        public int DockedWorldId = -1;
        public bool IsUnmannedRoboPilot;
        public long CreatedEventSeq;
        public long RetiredEventSeq;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            WriteBoundedString(writer, RocketGuid, MaxKeyBytes);
            writer.Write(CraftNetId);
            writer.Write(CabinWorldId);
            writer.Write(CabinGeneration);
            WriteBoundedString(writer, OriginWorldKey, MaxKeyBytes);
            WriteBoundedString(writer, OwnerPlayerKey, MaxKeyBytes);
            writer.Write(OwnershipRevision);
            writer.Write((byte)DomainKind);
            writer.Write(DockedWorldId);
            writer.Write(IsUnmannedRoboPilot);
            writer.Write(CreatedEventSeq);
            writer.Write(RetiredEventSeq);
        }

        public static WireRocketIdentityEntry Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(WireRocketIdentityEntry));
            return new WireRocketIdentityEntry
            {
                RocketGuid = ReadBoundedString(reader, MaxKeyBytes),
                CraftNetId = reader.ReadInt32(),
                CabinWorldId = ReadWorldId(reader, allowUnset: true, nameof(CabinWorldId)),
                CabinGeneration = ReadCount(reader, int.MaxValue, nameof(CabinGeneration)),
                OriginWorldKey = ReadBoundedString(reader, MaxKeyBytes),
                OwnerPlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                OwnershipRevision = reader.ReadInt64(),
                DomainKind = (WireRocketDomainKind)ReadEnumByte(reader, (byte)WireRocketDomainKind.Retired, nameof(DomainKind)),
                DockedWorldId = ReadWorldId(reader, allowUnset: true, nameof(DockedWorldId)),
                IsUnmannedRoboPilot = reader.ReadBoolean(),
                CreatedEventSeq = reader.ReadInt64(),
                RetiredEventSeq = reader.ReadInt64()
            };
        }
    }

    /// <summary>
    /// ActiveSeconds governs ONLY Class B (day phase, schedule slot, clock UI) for this flying rocket cabin/craft.
    /// Class C global GameClock absolute timestamps are NEVER shifted by FlightClock.
    /// </summary>
    public sealed class WireFlightClockEntry
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public string RocketGuid = string.Empty;
        public int CabinWorldId = -1;
        public long DomainRevision;
        public double ActiveSeconds;
        public WirePauseReasons PauseReasons = WirePauseReasons.None;
        public bool IsUnmannedRoboPilot;
        public List<string> ExpeditionMemberKeys = new List<string>();
        public long SampleServerTick;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            WriteBoundedString(writer, RocketGuid, MaxKeyBytes);
            writer.Write(CabinWorldId);
            writer.Write(DomainRevision);
            writer.Write(ActiveSeconds);
            writer.Write((byte)PauseReasons);
            writer.Write(IsUnmannedRoboPilot);
            WriteStringList(writer, ExpeditionMemberKeys, MaxExpeditionMembers, MaxKeyBytes);
            writer.Write(SampleServerTick);
        }

        public static WireFlightClockEntry Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(WireFlightClockEntry));
            return new WireFlightClockEntry
            {
                RocketGuid = ReadBoundedString(reader, MaxKeyBytes),
                CabinWorldId = ReadWorldId(reader, allowUnset: true, nameof(CabinWorldId)),
                DomainRevision = reader.ReadInt64(),
                ActiveSeconds = ReadFiniteDouble(reader, nameof(ActiveSeconds)),
                PauseReasons = ReadPauseReasons(reader),
                IsUnmannedRoboPilot = reader.ReadBoolean(),
                ExpeditionMemberKeys = ReadStringList(reader, MaxExpeditionMembers, MaxKeyBytes, nameof(ExpeditionMemberKeys)),
                SampleServerTick = reader.ReadInt64()
            };
        }
    }

    public sealed class WireRollbackAffectedWorld
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public int WorldId = -1;
        public string WorldKey = string.Empty;
        public string WorldDisplayName = string.Empty;
        public string OwnerPlayerKey = string.Empty;
        public double ExpectedActiveSecondsLoss;
        public int AffectedDuplicantCount;
        public int AffectedRocketCount;
        public bool CrossesTopologyBoundary;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(WorldId);
            WriteBoundedString(writer, WorldKey, MaxKeyBytes);
            WriteBoundedString(writer, WorldDisplayName, MaxNameBytes);
            WriteBoundedString(writer, OwnerPlayerKey, MaxKeyBytes);
            writer.Write(ExpectedActiveSecondsLoss);
            writer.Write(AffectedDuplicantCount);
            writer.Write(AffectedRocketCount);
            writer.Write(CrossesTopologyBoundary);
        }

        public static WireRollbackAffectedWorld Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(WireRollbackAffectedWorld));
            return new WireRollbackAffectedWorld
            {
                WorldId = ReadWorldId(reader, allowUnset: false, nameof(WorldId)),
                WorldKey = ReadBoundedString(reader, MaxKeyBytes),
                WorldDisplayName = ReadBoundedString(reader, MaxNameBytes),
                OwnerPlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                ExpectedActiveSecondsLoss = ReadFiniteDouble(reader, nameof(ExpectedActiveSecondsLoss)),
                AffectedDuplicantCount = ReadCount(reader, int.MaxValue, nameof(AffectedDuplicantCount)),
                AffectedRocketCount = ReadCount(reader, int.MaxValue, nameof(AffectedRocketCount)),
                CrossesTopologyBoundary = reader.ReadBoolean()
            };
        }
    }

    public sealed class WireRollbackOfflineFloorEntry
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public string PlayerKey = string.Empty;
        public string PlayerDisplayName = string.Empty;
        public long FloorUtcTicks;
        public string FloorCheckpointFile = string.Empty;
        public bool WouldLoseProgress;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            WriteBoundedString(writer, PlayerKey, MaxKeyBytes);
            WriteBoundedString(writer, PlayerDisplayName, MaxNameBytes);
            writer.Write(FloorUtcTicks);
            WriteBoundedString(writer, FloorCheckpointFile, MaxNameBytes);
            writer.Write(WouldLoseProgress);
        }

        public static WireRollbackOfflineFloorEntry Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(WireRollbackOfflineFloorEntry));
            return new WireRollbackOfflineFloorEntry
            {
                PlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                PlayerDisplayName = ReadBoundedString(reader, MaxNameBytes),
                FloorUtcTicks = reader.ReadInt64(),
                FloorCheckpointFile = ReadBoundedString(reader, MaxNameBytes),
                WouldLoseProgress = reader.ReadBoolean()
            };
        }
    }

    public sealed class UniverseAuthoritySnapshotData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public int SchemaVersion = 1;
        public string UniverseGuid = string.Empty;
        public string BranchGuid = string.Empty;
        public long Revision;
        public long LedgerAnchorSeq;
        public long ServerUtcTicks;
        public List<WireWorldAuthorityEntry> Worlds = new List<WireWorldAuthorityEntry>();
        public List<WireRocketIdentityEntry> Rockets = new List<WireRocketIdentityEntry>();
        public List<WireFlightClockEntry> FlightClocks = new List<WireFlightClockEntry>();

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(SchemaVersion);
            WriteBoundedString(writer, UniverseGuid, MaxKeyBytes);
            WriteBoundedString(writer, BranchGuid, MaxKeyBytes);
            writer.Write(Revision);
            writer.Write(LedgerAnchorSeq);
            writer.Write(ServerUtcTicks);
            WriteEntries(writer, Worlds, MaxWorlds, (w, entry) => (entry ?? new WireWorldAuthorityEntry()).Write(w));
            WriteEntries(writer, Rockets, MaxRockets, (w, entry) => (entry ?? new WireRocketIdentityEntry()).Write(w));
            WriteEntries(writer, FlightClocks, MaxFlightClocks, (w, entry) => (entry ?? new WireFlightClockEntry()).Write(w));
        }

        public static UniverseAuthoritySnapshotData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(UniverseAuthoritySnapshotData));
            return new UniverseAuthoritySnapshotData
            {
                SchemaVersion = ReadCount(reader, int.MaxValue, nameof(SchemaVersion)),
                UniverseGuid = ReadBoundedString(reader, MaxKeyBytes),
                BranchGuid = ReadBoundedString(reader, MaxKeyBytes),
                Revision = reader.ReadInt64(),
                LedgerAnchorSeq = reader.ReadInt64(),
                ServerUtcTicks = reader.ReadInt64(),
                Worlds = ReadEntries(reader, MaxWorlds, nameof(Worlds), WireWorldAuthorityEntry.Read),
                Rockets = ReadEntries(reader, MaxRockets, nameof(Rockets), WireRocketIdentityEntry.Read),
                FlightClocks = ReadEntries(reader, MaxFlightClocks, nameof(FlightClocks), WireFlightClockEntry.Read)
            };
        }
    }

    public sealed class RocketIdentityDeltaData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public long Revision;
        public WireRocketDeltaOp Op = WireRocketDeltaOp.Upsert;
        public WireRocketIdentityEntry Rocket = new WireRocketIdentityEntry();
        public string Reason = string.Empty;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Revision);
            writer.Write((byte)Op);
            (Rocket ?? new WireRocketIdentityEntry()).Write(writer);
            WriteBoundedString(writer, Reason, MaxMessageBytes);
        }

        public static RocketIdentityDeltaData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(RocketIdentityDeltaData));
            return new RocketIdentityDeltaData
            {
                Revision = reader.ReadInt64(),
                Op = (WireRocketDeltaOp)ReadEnumByte(reader, (byte)WireRocketDeltaOp.DomainChanged, nameof(Op)),
                Rocket = WireRocketIdentityEntry.Read(reader),
                Reason = ReadBoundedString(reader, MaxMessageBytes)
            };
        }
    }

    public sealed class OutpostMembershipData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public long Revision;
        public WireOutpostMembershipOp Op = WireOutpostMembershipOp.SnapshotSync;
        public int WorldId = -1;
        public string WorldKey = string.Empty;
        public string ActorPlayerKey = string.Empty;
        public string TargetPlayerKey = string.Empty;
        public WireOutpostMode Mode = WireOutpostMode.PublicFrontier;
        public string PrimaryOwnerKey = string.Empty;
        public List<string> MemberPlayerKeys = new List<string>();
        public List<string> PendingInviteKeys = new List<string>();
        public WirePauseReasons PauseReasons = WirePauseReasons.None;
        public bool FirstReconnectManualTransition;
        public string ManualPauseActorKey = string.Empty;
        public long ManualPauseLeaseExpiresUtcTicks;
        public string Reason = string.Empty;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Revision);
            writer.Write((byte)Op);
            writer.Write(WorldId);
            WriteBoundedString(writer, WorldKey, MaxKeyBytes);
            WriteBoundedString(writer, ActorPlayerKey, MaxKeyBytes);
            WriteBoundedString(writer, TargetPlayerKey, MaxKeyBytes);
            writer.Write((byte)Mode);
            WriteBoundedString(writer, PrimaryOwnerKey, MaxKeyBytes);
            WriteStringList(writer, MemberPlayerKeys, MaxMembersPerOutpost, MaxKeyBytes);
            WriteStringList(writer, PendingInviteKeys, MaxPendingInvitesPerOutpost, MaxKeyBytes);
            writer.Write((byte)PauseReasons);
            writer.Write(FirstReconnectManualTransition);
            WriteBoundedString(writer, ManualPauseActorKey, MaxKeyBytes);
            writer.Write(ManualPauseLeaseExpiresUtcTicks);
            WriteBoundedString(writer, Reason, MaxMessageBytes);
        }

        public static OutpostMembershipData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(OutpostMembershipData));
            long revision = reader.ReadInt64();
            var op = (WireOutpostMembershipOp)ReadEnumByte(reader, (byte)WireOutpostMembershipOp.StatusQuery, nameof(Op));
            return new OutpostMembershipData
            {
                Revision = revision,
                Op = op,
                WorldId = ReadWorldId(reader, allowUnset: true, nameof(WorldId)),
                WorldKey = ReadBoundedString(reader, MaxKeyBytes),
                ActorPlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                TargetPlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                Mode = (WireOutpostMode)ReadEnumByte(reader, (byte)WireOutpostMode.Home, nameof(Mode)),
                PrimaryOwnerKey = ReadBoundedString(reader, MaxKeyBytes),
                MemberPlayerKeys = ReadStringList(reader, MaxMembersPerOutpost, MaxKeyBytes, nameof(MemberPlayerKeys)),
                PendingInviteKeys = ReadStringList(reader, MaxPendingInvitesPerOutpost, MaxKeyBytes, nameof(PendingInviteKeys)),
                PauseReasons = ReadPauseReasons(reader),
                FirstReconnectManualTransition = reader.ReadBoolean(),
                ManualPauseActorKey = ReadBoundedString(reader, MaxKeyBytes),
                ManualPauseLeaseExpiresUtcTicks = reader.ReadInt64(),
                Reason = ReadBoundedString(reader, MaxMessageBytes)
            };
        }
    }

    public sealed class FlightClockSnapshotData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public long Revision;
        public long SampleServerTick;
        public long ServerUtcTicks;
        public bool FullSnapshot;
        public List<WireFlightClockEntry> Clocks = new List<WireFlightClockEntry>();

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Revision);
            writer.Write(SampleServerTick);
            writer.Write(ServerUtcTicks);
            writer.Write(FullSnapshot);
            WriteEntries(writer, Clocks, MaxFlightClocks, (w, entry) => (entry ?? new WireFlightClockEntry()).Write(w));
        }

        public static FlightClockSnapshotData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(FlightClockSnapshotData));
            return new FlightClockSnapshotData
            {
                Revision = reader.ReadInt64(),
                SampleServerTick = reader.ReadInt64(),
                ServerUtcTicks = reader.ReadInt64(),
                FullSnapshot = reader.ReadBoolean(),
                Clocks = ReadEntries(reader, MaxFlightClocks, nameof(Clocks), WireFlightClockEntry.Read)
            };
        }
    }

    public sealed class RollbackPreviewData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public string PlanId = string.Empty;
        public int PlanRevision;
        public string BranchGuid = string.Empty;
        public string CheckpointFileName = string.Empty;
        public long CheckpointUtcTicks;
        public int TargetWorldId = -1;
        public string TargetWorldKey = string.Empty;
        public string RequesterPlayerKey = string.Empty;
        public WireRollbackTier Tier = WireRollbackTier.None;
        public List<WireRollbackAffectedWorld> AffectedWorlds = new List<WireRollbackAffectedWorld>();
        public List<string> AffectedRocketGuids = new List<string>();
        public List<string> AffectedDuplicantNames = new List<string>();
        public List<string> RequiredApproverKeys = new List<string>();
        public List<string> ApprovedPlayerKeys = new List<string>();
        public List<string> DeclinedPlayerKeys = new List<string>();
        public List<string> Blockers = new List<string>();
        public List<string> BoundarySummaries = new List<string>();
        public List<WireRollbackOfflineFloorEntry> OfflineFloors = new List<WireRollbackOfflineFloorEntry>();
        public string EarliestSafeCheckpointFile = string.Empty;
        public long EarliestSafeCheckpointUtcTicks;
        public bool BlockedByOfflineFloorForNonHost;
        public List<string> HostEmergencyWarnings = new List<string>();
        public long ExpiresUtcTicks;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            WriteBoundedString(writer, PlanId, MaxKeyBytes);
            writer.Write(PlanRevision);
            WriteBoundedString(writer, BranchGuid, MaxKeyBytes);
            WriteBoundedString(writer, CheckpointFileName, MaxNameBytes);
            writer.Write(CheckpointUtcTicks);
            writer.Write(TargetWorldId);
            WriteBoundedString(writer, TargetWorldKey, MaxKeyBytes);
            WriteBoundedString(writer, RequesterPlayerKey, MaxKeyBytes);
            writer.Write((byte)Tier);
            WriteEntries(writer, AffectedWorlds, MaxWorlds, (w, entry) => (entry ?? new WireRollbackAffectedWorld()).Write(w));
            WriteStringList(writer, AffectedRocketGuids, MaxRockets, MaxKeyBytes);
            WriteStringList(writer, AffectedDuplicantNames, MaxSummaryItems, MaxNameBytes);
            WriteStringList(writer, RequiredApproverKeys, MaxApprovers, MaxKeyBytes);
            WriteStringList(writer, ApprovedPlayerKeys, MaxApprovers, MaxKeyBytes);
            WriteStringList(writer, DeclinedPlayerKeys, MaxApprovers, MaxKeyBytes);
            WriteStringList(writer, Blockers, MaxBlockers, MaxMessageBytes);
            WriteStringList(writer, BoundarySummaries, MaxSummaryItems, MaxMessageBytes);
            WriteEntries(writer, OfflineFloors, MaxOfflineFloors, (w, entry) => (entry ?? new WireRollbackOfflineFloorEntry()).Write(w));
            WriteBoundedString(writer, EarliestSafeCheckpointFile, MaxNameBytes);
            writer.Write(EarliestSafeCheckpointUtcTicks);
            writer.Write(BlockedByOfflineFloorForNonHost);
            WriteStringList(writer, HostEmergencyWarnings, MaxHostWarnings, MaxMessageBytes);
            writer.Write(ExpiresUtcTicks);
        }

        public static RollbackPreviewData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(RollbackPreviewData));
            return new RollbackPreviewData
            {
                PlanId = ReadBoundedString(reader, MaxKeyBytes),
                PlanRevision = reader.ReadInt32(),
                BranchGuid = ReadBoundedString(reader, MaxKeyBytes),
                CheckpointFileName = ReadBoundedString(reader, MaxNameBytes),
                CheckpointUtcTicks = reader.ReadInt64(),
                TargetWorldId = ReadWorldId(reader, allowUnset: true, nameof(TargetWorldId)),
                TargetWorldKey = ReadBoundedString(reader, MaxKeyBytes),
                RequesterPlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                Tier = (WireRollbackTier)ReadEnumByte(reader, (byte)WireRollbackTier.Blocked, nameof(Tier)),
                AffectedWorlds = ReadEntries(reader, MaxWorlds, nameof(AffectedWorlds), WireRollbackAffectedWorld.Read),
                AffectedRocketGuids = ReadStringList(reader, MaxRockets, MaxKeyBytes, nameof(AffectedRocketGuids)),
                AffectedDuplicantNames = ReadStringList(reader, MaxSummaryItems, MaxNameBytes, nameof(AffectedDuplicantNames)),
                RequiredApproverKeys = ReadStringList(reader, MaxApprovers, MaxKeyBytes, nameof(RequiredApproverKeys)),
                ApprovedPlayerKeys = ReadStringList(reader, MaxApprovers, MaxKeyBytes, nameof(ApprovedPlayerKeys)),
                DeclinedPlayerKeys = ReadStringList(reader, MaxApprovers, MaxKeyBytes, nameof(DeclinedPlayerKeys)),
                Blockers = ReadStringList(reader, MaxBlockers, MaxMessageBytes, nameof(Blockers)),
                BoundarySummaries = ReadStringList(reader, MaxSummaryItems, MaxMessageBytes, nameof(BoundarySummaries)),
                OfflineFloors = ReadEntries(reader, MaxOfflineFloors, nameof(OfflineFloors), WireRollbackOfflineFloorEntry.Read),
                EarliestSafeCheckpointFile = ReadBoundedString(reader, MaxNameBytes),
                EarliestSafeCheckpointUtcTicks = reader.ReadInt64(),
                BlockedByOfflineFloorForNonHost = reader.ReadBoolean(),
                HostEmergencyWarnings = ReadStringList(reader, MaxHostWarnings, MaxMessageBytes, nameof(HostEmergencyWarnings)),
                ExpiresUtcTicks = reader.ReadInt64()
            };
        }
    }

    public sealed class RollbackCoSignData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public string PlanId = string.Empty;
        public int PlanRevision;
        public string ActorPlayerKey = string.Empty;
        public WireRollbackCoSignDecision Decision = WireRollbackCoSignDecision.Pending;
        public bool IsHostEmergencyOverride;
        public string Reason = string.Empty;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            WriteBoundedString(writer, PlanId, MaxKeyBytes);
            writer.Write(PlanRevision);
            WriteBoundedString(writer, ActorPlayerKey, MaxKeyBytes);
            writer.Write((byte)Decision);
            writer.Write(IsHostEmergencyOverride);
            WriteBoundedString(writer, Reason, MaxMessageBytes);
        }

        public static RollbackCoSignData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(RollbackCoSignData));
            return new RollbackCoSignData
            {
                PlanId = ReadBoundedString(reader, MaxKeyBytes),
                PlanRevision = reader.ReadInt32(),
                ActorPlayerKey = ReadBoundedString(reader, MaxKeyBytes),
                Decision = (WireRollbackCoSignDecision)ReadEnumByte(reader, (byte)WireRollbackCoSignDecision.HostEmergencyOverride, nameof(Decision)),
                IsHostEmergencyOverride = reader.ReadBoolean(),
                Reason = ReadBoundedString(reader, MaxMessageBytes)
            };
        }
    }

    public sealed class RollbackStatusData
    {
        public const byte FormatVersion = UniverseAuthorityWireLimits.CurrentWireVersion;

        public string PlanId = string.Empty;
        public int Revision;
        public WireRollbackTier Tier = WireRollbackTier.None;
        public WireRollbackState State = WireRollbackState.Idle;
        public string CheckpointFileName = string.Empty;
        public int TargetWorldId = -1;
        public int ApprovedCount;
        public int RequiredCount;
        public bool IsHostEmergencyOverride;
        public string Reason = string.Empty;
        public long UpdatedUtcTicks;

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            WriteBoundedString(writer, PlanId, MaxKeyBytes);
            writer.Write(Revision);
            writer.Write((byte)Tier);
            writer.Write((byte)State);
            WriteBoundedString(writer, CheckpointFileName, MaxNameBytes);
            writer.Write(TargetWorldId);
            writer.Write(ApprovedCount);
            writer.Write(RequiredCount);
            writer.Write(IsHostEmergencyOverride);
            WriteBoundedString(writer, Reason, MaxMessageBytes);
            writer.Write(UpdatedUtcTicks);
        }

        public static RollbackStatusData Read(BinaryReader reader)
        {
            ReadVersion(reader, FormatVersion, nameof(RollbackStatusData));
            return new RollbackStatusData
            {
                PlanId = ReadBoundedString(reader, MaxKeyBytes),
                Revision = reader.ReadInt32(),
                Tier = (WireRollbackTier)ReadEnumByte(reader, (byte)WireRollbackTier.Blocked, nameof(Tier)),
                State = (WireRollbackState)ReadEnumByte(reader, (byte)WireRollbackState.Failed, nameof(State)),
                CheckpointFileName = ReadBoundedString(reader, MaxNameBytes),
                TargetWorldId = ReadWorldId(reader, allowUnset: true, nameof(TargetWorldId)),
                ApprovedCount = ReadCount(reader, int.MaxValue, nameof(ApprovedCount)),
                RequiredCount = ReadCount(reader, int.MaxValue, nameof(RequiredCount)),
                IsHostEmergencyOverride = reader.ReadBoolean(),
                Reason = ReadBoundedString(reader, MaxMessageBytes),
                UpdatedUtcTicks = reader.ReadInt64()
            };
        }
    }
}
