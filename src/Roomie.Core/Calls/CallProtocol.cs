using System.Text.Json;
using Roomie.Core.Protocol;

namespace Roomie.Core.Calls;

/// <summary>Why a call ended, as carried by <c>CALL_END</c>.</summary>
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

/// <summary>The two halves of agreeing how sound and picture travel.</summary>
public static class CallSignalKinds
{
    public const string Offer = "offer";
    public const string Answer = "answer";
}

public sealed record CallInvitePayload(Guid CallId, bool Video);

public sealed record CallAcceptPayload(Guid CallId);

public sealed record CallSignalPayload(Guid CallId, string Kind, string Sdp);

public sealed record CallEndPayload(Guid CallId, string Reason);

/// <summary>The shape of call messages (architecture.md §16).</summary>
public static class CallProtocol
{
    /// <summary>Far above a real description of one sound and one picture stream, and within a control frame.</summary>
    public const int MaxSdpLength = 32 * 1024;

    public static RmpPayloadCheck CheckInvite(JsonElement payload) =>
        Result(SessionPayloads.TryDeserialize<CallInvitePayload>(payload) is { } p && p.CallId != Guid.Empty);

    public static RmpPayloadCheck CheckAccept(JsonElement payload) =>
        Result(SessionPayloads.TryDeserialize<CallAcceptPayload>(payload) is { } p && p.CallId != Guid.Empty);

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

    private static RmpPayloadCheck Result(bool isValid) => isValid ? RmpPayloadCheck.Valid : RmpPayloadCheck.Malformed;
}
