// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Net;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

internal sealed record PsnBinding(Socket Socket, IPEndPoint Local, IPEndPoint? External);
