// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
namespace ChikaiSharp.Services;

internal sealed record PsnIdentity(ushort Sid, byte[] Hash);
