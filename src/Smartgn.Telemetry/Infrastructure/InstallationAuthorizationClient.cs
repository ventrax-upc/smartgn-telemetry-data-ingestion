using System.Net;
using Smartgn.Telemetry.Application;
using Smartgn.Telemetry.Domain;

namespace Smartgn.Telemetry.Infrastructure;

/// <summary>
/// Asks Installation &amp; Device Management whether a device is currently
/// provisioned and associated:
/// GET /internal/v1/devices/{deviceId}/authorization.
/// An unavailable dependency returns a transient outcome so MQTT
/// can retry authorization before acknowledging the reading.
/// </summary>
public sealed class InstallationAuthorizationClient(HttpClient httpClient) : IDeviceAuthorizationClient
{
    public async Task<DeviceAuthorizationResult> AuthorizeAsync(
        string deviceId,
        long associationVersion,
        CancellationToken cancellationToken = default)
    {
        try
        {
            using var response = await httpClient.GetAsync(
                AuthorizationPath(deviceId, associationVersion),
                cancellationToken);

            if (response.StatusCode is HttpStatusCode.Forbidden)
            {
                return new DeviceAuthorizationResult(false, "device_forbidden");
            }

            if (response.StatusCode is HttpStatusCode.NotFound)
            {
                return new DeviceAuthorizationResult(false, "device_unknown");
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized)
            {
                return new DeviceAuthorizationResult(false, "service_token_rejected", IsTransient: true);
            }

            if (!response.IsSuccessStatusCode)
            {
                return new DeviceAuthorizationResult(false, "installation_unavailable", IsTransient: true);
            }

            var authorization = await response.Content.ReadFromJsonAsync<AuthorizationResponse>(cancellationToken);
            if (authorization is null ||
                !string.Equals(authorization.DeviceId, deviceId, StringComparison.Ordinal) ||
                authorization.AssociationVersion != associationVersion)
            {
                return new DeviceAuthorizationResult(false, "installation_contract_invalid", IsTransient: true);
            }

            return authorization.Authorized
                ? new DeviceAuthorizationResult(true, null)
                : new DeviceAuthorizationResult(false, "device_forbidden");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new DeviceAuthorizationResult(false, "installation_timeout", IsTransient: true);
        }
        catch (HttpRequestException)
        {
            return new DeviceAuthorizationResult(false, "installation_unavailable", IsTransient: true);
        }
    }

    public async Task<DeviceAssociation?> ReadAssociationAsync(
        string deviceId, long version, CancellationToken cancellationToken)
    {
        using var response = await httpClient.GetAsync(AuthorizationPath(deviceId, version), cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var record = await response.Content.ReadFromJsonAsync<AuthorizationResponse>(cancellationToken);
        if (record?.DeviceId != deviceId)
            throw new InvalidOperationException("Installation returned an unexpected device identity.");
        if (record.Association is { } association &&
            (association.DeviceId != deviceId || association.Version != version))
            throw new InvalidOperationException("Installation returned an unexpected association version.");
        return record.Association;
    }

    private static string AuthorizationPath(string deviceId, long version) =>
        $"/internal/v1/devices/{Uri.EscapeDataString(deviceId)}/authorization?associationVersion={version}";

    private sealed record AuthorizationResponse(
        string DeviceId, long AssociationVersion, bool Authorized, DeviceAssociation? Association);
}
