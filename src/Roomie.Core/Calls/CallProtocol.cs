using System.Text.Json;
using Roomie.Core.Identity;
using Roomie.Core.Protocol;

namespace Roomie.Core.Calls;

/// <summary>Why someone left or never joined a call, as carried by <c>CALL_END</c>.</summary>
public static class CallEndReasons
{
    public const string HungUp = "hung-up";
    public const string Declined = "declined";
    public const string Canceled = "canceled";
    public const string Busy = "busy";
    public const string NoAnswer = "no-answer";
    public const string Failed = "failed";

    public static bool IsKnown(string reason) => reason is HungUp or Declined or Canceled or Busy or NoAnswer or Failed;
}

/// <summary>The two halves of agreeing how sound and picture travel between two of the people in a call.</summary>
public static class CallSignalKinds
{
    public const string Offer = "offer";
    public const string Answer = "answer";
}

/// <summary>Someone in a call or being rung. The name is a claim, used only for someone this device isn't paired with.</summary>
public sealed record CallPerson(Guid Id, string Name);

/// <param name="People">Everyone in the call or being rung, including the sender and the recipient.</param>
/// <param name="GroupId">The group whose call this is, or null.</param>
/// <param name="IsOngoing">Others are already talking, so a call to the same group that is only ringing gives way to this one.</param>
public sealed record CallInvitePayload(Guid CallId, bool Video, bool IsOngoing, IReadOnlyList<CallPerson> People, string? GroupId = null);

/// <summary>The sender is in the call now.</summary>
public sealed record CallJoinPayload(Guid CallId);

/// <summary>The sender is ringing more people.</summary>
public sealed record CallAddPayload(Guid CallId, IReadOnlyList<CallPerson> People);

public sealed record CallSignalPayload(Guid CallId, string Kind, string Sdp);

/// <summary>The sender left, or won't be joining. From the person who rang, it also stops the ringing.</summary>
public sealed record CallEndPayload(Guid CallId, string Reason);

/// <summary>The shape of call messages (architecture.md §16).</summary>
public static class CallProtocol
{
    /// <summary>Each person sends their picture to every other one, which is what limits this.</summary>
    public const int MaxPeople = 8;

    /// <summary>Far above a real description of one sound and one picture stream, and within a control frame.</summary>
    public const int MaxSdpLength = 32 * 1024;

    private const int MaxGroupIdLength = 64;

    public static RmpPayloadCheck CheckInvite(JsonElement payload) =>
        Result(SessionPayloads.TryDeserialize<CallInvitePayload>(payload) is { } p
            && p.CallId != Guid.Empty
            && p.GroupId is null or { Length: > 0 and <= MaxGroupIdLength }
            && p.People.Count >= 2 && ArePeople(p.People));

    public static RmpPayloadCheck CheckJoin(JsonElement payload) =>
        Result(SessionPayloads.TryDeserialize<CallJoinPayload>(payload) is { } p && p.CallId != Guid.Empty);

    public static RmpPayloadCheck CheckAdd(JsonElement payload) =>
        Result(SessionPayloads.TryDeserialize<CallAddPayload>(payload) is { } p && p.CallId != Guid.Empty && p.People.Count >= 1 && ArePeople(p.People));

    public static RmpPayloadCheck CheckEnd(JsonElement payload) =>
        Result(SessionPayloads.TryDeserialize<CallEndPayload>(payload) is { } p && p.CallId != Guid.Empty && CallEndReasons.IsKnown(p.Reason));

    public static RmpPayloadCheck CheckSignal(JsonElement payload)
    {
        if (SessionPayloads.TryDeserialize<CallSignalPayload>(payload) is not { } signal)
        {
            return RmpPayloadCheck.Malformed;
        }

        return signal.Sdp.Length > MaxSdpLength ? RmpPayloadCheck.TooLarge : Result(signal.CallId != Guid.Empty && IsSignal(signal.Kind, signal.Sdp));
    }

    public static bool IsSignal(string? kind, string? sdp) =>
        kind is CallSignalKinds.Offer or CallSignalKinds.Answer
        && sdp is { Length: <= MaxSdpLength }
        && sdp.StartsWith("v=0", StringComparison.Ordinal);

    private static bool ArePeople(IReadOnlyList<CallPerson> people) =>
        people.Count <= MaxPeople
        && people.All(p => p is not null && p.Id != Guid.Empty && Username.TryNormalize(p.Name, out var normalized, out _) && normalized == p.Name)
        && people.Select(p => p.Id).Distinct().Count() == people.Count;

    private static RmpPayloadCheck Result(bool isValid) => isValid ? RmpPayloadCheck.Valid : RmpPayloadCheck.Malformed;
}
