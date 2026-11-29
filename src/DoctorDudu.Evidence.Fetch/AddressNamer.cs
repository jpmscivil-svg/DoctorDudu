using System.Net;

namespace DoctorDudu.Evidence.Fetch;

/// <summary>Turns a public IP address into a host name (reverse DNS). Implemented by the web module only.</summary>
public interface IAddressNamer
{
    Task<string?> NameAsync(IPAddress address, CancellationToken ct);
}
