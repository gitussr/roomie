using System.Text.Json;
using Roomie.Core.Protocol;

namespace Roomie.Core.Profiles;

/// <summary>Whether someone is likely to answer, while their device is connected.</summary>
public enum PresenceStatus
{
    Available,

    /// <summary>Nobody has used that computer for a while, or it's locked. Set by Roomie, never by the person.</summary>
    Away,

    /// <summary>Set by the person, and stays until they change it or close Roomie.</summary>
    Busy,
}

/// <summary>The payload of a <c>PRESENCE</c>: <c>available</c>, <c>away</c> or <c>busy</c>.</summary>
public sealed record PresencePayload(string Status);

/// <summary>The rules for a device's status (architecture.md §15).</summary>
public static class PresenceProtocol
{
    /// <summary>How long without a key press or mouse movement counts as away.</summary>
    public static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(5);

    /// <summary>Busy wins, because the person chose it and leaving the desk doesn't change it.</summary>
    public static PresenceStatus Decide(bool isBusy, bool isLocked, TimeSpan idle) =>
        isBusy ? PresenceStatus.Busy
        : isLocked || idle >= AwayAfter ? PresenceStatus.Away
        : PresenceStatus.Available;

    public static PresencePayload ToPayload(PresenceStatus status) => new(status switch
    {
        PresenceStatus.Available => "available",
        PresenceStatus.Away => "away",
        PresenceStatus.Busy => "busy",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    });

    public static bool TryRead(JsonElement payload, out PresenceStatus status)
    {
        PresenceStatus? read = SessionPayloads.TryDeserialize<PresencePayload>(payload)?.Status switch
        {
            "available" => PresenceStatus.Available,
            "away" => PresenceStatus.Away,
            "busy" => PresenceStatus.Busy,
            _ => null,
        };
        status = read ?? PresenceStatus.Available;
        return read is not null;
    }

    public static RmpPayloadCheck Check(JsonElement payload) =>
        TryRead(payload, out _) ? RmpPayloadCheck.Valid : RmpPayloadCheck.Malformed;
}
