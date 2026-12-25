// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Net;

namespace ChikaiSharp.Services;

internal sealed record PsnEndpoint(string Type, IPEndPoint Address)
{
    public object Wire(IPEndPoint? mapped = null) =>
        new
        {
            type = Type,
            addr = Address.Address.ToString(),
            mappedAddr = mapped?.Address.ToString() ?? "0.0.0.0",
            port = Address.Port,
            mappedPort = mapped?.Port ?? 0,
        };
}
