namespace Starward.Core.Passport;

public interface IPassportDeviceProvider
{
    Task<(string DeviceId, string DeviceFp)> GetLoginDeviceAsync(ServerRegion region, CancellationToken cancellationToken = default);
}
