using System.Net.Http.Json;
using System.Text.Json;
using Aiursoft.NugetNinja.Core.Model.Framework;
using Aiursoft.NugetNinja.Core.Model.Workspace;
using Aiursoft.NugetNinja.Core.Services.Nuget;
using Aiursoft.NugetNinja.Core.Services.Nuget.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Aiursoft.NugetNinja.Core.Services.Analyser;

public sealed record MajorBumpGuardResult(
    bool IsAllowed,
    bool IsMajorUpgrade,
    NugetPackageLicenseInfo? CurrentLicense,
    NugetPackageLicenseInfo? TargetLicense,
    string? BlockReason)
{
    public static MajorBumpGuardResult NotMajorUpgrade() =>
        new(true, false, null, null, null);

    public static MajorBumpGuardResult Allowed(
        NugetPackageLicenseInfo currentLicense,
        NugetPackageLicenseInfo targetLicense) =>
        new(true, true, currentLicense, targetLicense, null);

    public static MajorBumpGuardResult Blocked(
        NugetPackageLicenseInfo? currentLicense,
        NugetPackageLicenseInfo? targetLicense,
        string reason) =>
        new(false, true, currentLicense, targetLicense, reason);
}

public class MajorBumpLicenseGuard(
    ILogger<MajorBumpLicenseGuard> logger,
    NugetService nugetService,
    HttpClient httpClient,
    IOptions<AppSettings> options)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _s360Endpoint = options.Value.S360Endpoint;
    private readonly string _s360ApiKey = options.Value.S360ApiKey;

    public static bool IsMajorUpgrade(NugetVersion currentVersion, NugetVersion targetVersion)
    {
        return currentVersion.PrimaryVersion is { } current &&
               targetVersion.PrimaryVersion is { } target &&
               target.Major > current.Major;
    }

    public async Task<MajorBumpGuardResult> EvaluateAsync(
        string packageName,
        NugetVersion currentVersion,
        NugetVersion targetVersion,
        CancellationToken cancellationToken = default)
    {
        if (!IsMajorUpgrade(currentVersion, targetVersion))
        {
            return MajorBumpGuardResult.NotMajorUpgrade();
        }

        NugetPackageLicenseInfo currentLicense;
        NugetPackageLicenseInfo targetLicense;
        try
        {
            currentLicense = await nugetService.GetPackageLicenseInfo(new Package(packageName, currentVersion.ToString()));
            targetLicense = await nugetService.GetPackageLicenseInfo(new Package(packageName, targetVersion.ToString()));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogWarning(ex,
                "Failed to fetch NuGet .nuspec license metadata for major upgrade {Package} {CurrentVersion} -> {TargetVersion}.",
                packageName, currentVersion, targetVersion);
            return MajorBumpGuardResult.Blocked(
                null,
                null,
                $"Unable to verify .nuspec license metadata for major upgrade: {ex.Message}");
        }

        var licenseBlockReason = EvaluateNuspecLicenseContinuity(currentLicense, targetLicense);
        if (licenseBlockReason != null)
        {
            return MajorBumpGuardResult.Blocked(currentLicense, targetLicense, licenseBlockReason);
        }

        if (!string.IsNullOrWhiteSpace(_s360Endpoint))
        {
            var s360BlockReason = await EvaluateS360AdmissionAsync(packageName, targetVersion, cancellationToken);
            if (s360BlockReason != null)
            {
                return MajorBumpGuardResult.Blocked(currentLicense, targetLicense, s360BlockReason);
            }
        }

        return MajorBumpGuardResult.Allowed(currentLicense, targetLicense);
    }

    private static string? EvaluateNuspecLicenseContinuity(
        NugetPackageLicenseInfo currentLicense,
        NugetPackageLicenseInfo targetLicense)
    {
        if (targetLicense.Kind == NugetLicenseKind.File)
        {
            return $"Target major version uses a file-based license ({targetLicense.DisplayString}) instead of a verifiable SPDX expression (was {currentLicense.DisplayString}).";
        }

        if (targetLicense.Kind == NugetLicenseKind.None)
        {
            return $"Target major version has no declared license metadata in .nuspec (was {currentLicense.DisplayString}).";
        }

        if (currentLicense.Kind != targetLicense.Kind ||
            !string.Equals(currentLicense.Value, targetLicense.Value, StringComparison.OrdinalIgnoreCase))
        {
            return $"License changed across major upgrade from '{currentLicense.DisplayString}' to '{targetLicense.DisplayString}'.";
        }

        return null;
    }

    private async Task<string?> EvaluateS360AdmissionAsync(
        string packageName,
        NugetVersion targetVersion,
        CancellationToken cancellationToken)
    {
        var assessUrl = $"{_s360Endpoint.TrimEnd('/')}/api/artifacts/assess";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, assessUrl);
            request.Headers.Add("User-Agent", "Aiursoft.NugetNinja");
            if (!string.IsNullOrWhiteSpace(_s360ApiKey))
            {
                request.Headers.Add("X-S360-Key", _s360ApiKey);
            }

            request.Content = JsonContent.Create(new
            {
                dependencies = new[]
                {
                    new
                    {
                        ecosystem = "nuget",
                        name = packageName,
                        version = targetVersion.ToString(),
                        source = nugetService.EffectiveNugetServer
                    }
                }
            });

            using var response = await httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return $"S360 pre-check failed with HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).";
            }

            var payload = await response.Content.ReadFromJsonAsync<S360AssessResponse>(JsonOptions, cancellationToken);
            var decision = payload?.Decisions?.FirstOrDefault();
            if (decision == null)
            {
                return "S360 pre-check returned an empty decision payload.";
            }

            if (!decision.Trusted)
            {
                var detail = string.IsNullOrWhiteSpace(decision.Reason)
                    ? "Package version is not trusted by S360."
                    : decision.Reason;
                return $"S360 rejected target version: {detail}";
            }

            return null;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            logger.LogWarning(ex,
                "S360 pre-check request failed for {Package} {TargetVersion} at {Endpoint}.",
                packageName, targetVersion, assessUrl);
            return $"S360 pre-check could not be completed: {ex.Message}";
        }
    }

    private sealed class S360AssessResponse
    {
        public List<S360Decision>? Decisions { get; init; }
    }

    private sealed class S360Decision
    {
        public bool Trusted { get; init; }
        public string? Reason { get; init; }
    }
}
