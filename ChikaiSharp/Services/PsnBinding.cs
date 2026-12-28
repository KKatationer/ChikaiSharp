
using System.Net;
using System.Net.Sockets;

namespace ChikaiSharp.Services;

internal sealed record PsnBinding(Socket Socket, IPEndPoint Local, IPEndPoint? External);
