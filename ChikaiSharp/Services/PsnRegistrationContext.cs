using System.Net;

namespace ChikaiSharp.Services;

internal sealed record PsnRegistrationContext(IPAddress Local, byte[] Data1, byte[] Data2, byte[] Custom);
