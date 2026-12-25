// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
namespace ChikaiSharp.Services;

internal static class GaloisField
{
    internal static readonly byte[] Product = new byte[256 * 256];
    internal static readonly byte[] Inverse = new byte[256];

    static GaloisField()
    {
        for (int a = 1; a < 256; a++)
        {
            int offset = a << 8;
            for (int b = 1; b < 256; b++)
            {
                int value = Product[offset + (b >> 1)] << 1;
                if (value >= 256)
                    value ^= 0x11d;
                if ((b & 1) != 0)
                    value ^= a;
                Product[offset + b] = (byte)value;
                if (value == 1)
                    Inverse[a] = (byte)b;
            }
        }
    }
}
