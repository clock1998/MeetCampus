using System.Security.Cryptography;
using System.Text.Json;
using MeetCampus.Features.Matching.Models;

namespace MeetCampus.Features.Recommendations.Services;

internal static class ScoringInputFingerprint
{
    public static byte[] Create(ScoringInput input) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input));
}