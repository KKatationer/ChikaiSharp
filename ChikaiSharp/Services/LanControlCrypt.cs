// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ChikaiSharp.Services;

internal sealed class LanControlCrypt : IDisposable
{
    // rpcrypt.c bright_ambassador: only the first 16 bytes of each 0x70-byte row are indexed.
    private static readonly byte[] A4 = Convert.FromBase64String("30CCpi7Yayv1bF/1+yFptA3ArH4EtfB13l66+qYlVt51WCH+WI/QdfYgqlQ6RVTzYhxW8YaI284Qvz3e5vUCURpi60eSDKfgbDP1hOxpMdvtmNhPIz93KaylvNCPK4m5Ze6+2RbqqWYHl3FD3WTjAKoQts5z4+OM+F0OlT4aT753a1BHfPyk1CxNU8EmJpI4aWwehUjqM1uxKAnjJEd6EsNN6IN48Yxqs4d/Z99HxC8d7qH97YIZHpCHq9uAt7Kr9LWu/FMM7DbwtDDqm95gMYH1EnICNYdlAepP95W6sQmi7zqjDJlObtRku9KgODnoNr8gIRs0XL0sZMVvf7mRZfPSxV0diXgJu2o6CpwBTNkZf8I4lIrkLX//90VXIZiqeM9jU1cIEVVlG1Vejc5oLQLTLOz4jxRifHhHc+jVQC1An1ZU3pZlYXYGttsWyBwLdnf9hHu0PIcBCYlMD45EwAsMHyCqdVK1vKJV1gY/8WorsuRw2utJ5Bsf30XuWmloP5kmy2usriu8dfKNZP/SK7QneCvNFhCBsVn+5Bti0c8xQ4+FfVmo0iZMoPv422oSk+K85ybfd4jgkMAtIMmM+u8PxjtbTPEbNZK5dJ4PFiqzftkRGqNBxGUZHduS9D704M2m7iPvZIdlX/tfbClK+YCi4Gm8KeNICKbcvGjX14Q=");
    private static readonly byte[] A5 = Convert.FromBase64String("f66DIEc5tlsjm1ylN8TfWSqz/bIyhjznGpYUnbHZkHKIrOQUdyMEnjDsPyfnwrF2oe5d6sC5aO6iYbm0aRIJkP8juxiTVv9I2NNxocNhMINUBWuNQlYEAdgL54MKZrKUUhcoXOUQx3cDulGJc2ooaLFneHlMbrGXs7d/VKcCVTXnVmvDPO6JMdXxI1zsRTxVMxcgoHYXIz92rLTMB1piIliWFcn4GXugB7MByPzgtvQwtmiHUAaYVFErLlcVAR+Fuvo57M/oEogwg6Yq0gjVrvsvE4POCiTLQnqmJm1S1purykhTnjEFXVB45Q0th3yDP7wZrpAbzgIdddPRb9HC8EjwszcFTb5pJ9oEwjOjRbFxceDzzIumGIhtHi88a2mJ5sX5AMoynyCH1+oVGLvgJEUM58IavMz/bT8VV5QcoiVhorHvMaipAhqiifjs7pf2nZXzx13LEggsSeHVk2dSo57lRGLu676kmpU9s2k/2prz4gtyVROLlxJY9EpSNsZCbHjJi0S8hYCTumzj0jmVxlgUxaLZ7y2dl/fsVfcuTA/ouDSGRfz0YZNKfyw/69HOw9IcwQ5KRPd0zgBpQ5m9t30rmc4iOy3Jb004h0UgxWcRE+bnhmiSkwpxpVuVAa4JF9XXL55WhtGYnCSigoSt7gf6z+ob523B84oLIU5mR6Q=");
    private static readonly byte[] B4 = Convert.FromBase64String("dmWd5PdsRR9zQkfDkjL0OJvuta2jVoXDvZvvrFWYH68VFvvDCdOtpOqjSr7yiJo0ur2sc3rovK26XqbwuFpRKsGIfa70uIm1zt0nvm9sgY8hn5xdmHKjLnRJcK+FexRmv+glr8Lf86F29CuMbwHOlrpD9wJ6DncVRQOqhIhWse5VD27GzWvE8KEFaz/EyUeV6d4uMDzWRspQJfeiZuylbkGMsFF0MuqWznAcXCY0ZjoRHtDYmTeuNfrkC0xSDBI6GrAHJ4LFE4Y9tSL7fSpNRfWzJEotaUZRZZo3EX3enHwe+HCIffks9IBcb1Vz8qCQUn4sUDbQO/cf2EoGEfMhHzr33xyohdX4VGN1NuowWhMqjunarbJSlHRpcBnEyDbzvQ9vucdCef2sjxzMAZ9FOnEu8dczoq4tiWrLY+2NgxD1h/cY1npgXCtKGQrqP9Fb1W2tZb1S0hBxykvlcs2up0AkGUxRGVLMwnBjxjQclxR0rR4wiZ+EWP/VhEGmaBbIJMiKxTZC49T3r3Ssie5HLh0dfYmcIdCqqQHusnDHwxEw74z2I7/70LtRqfYdp9LH+cAVCMcQZ9FCEyciw+OUZtQTGSrynU7MKrPflcW2kTTcFdSAW9jsLknX2EUOfboJ2Gh18/mSjni+Q7koqS7eyXl9bVsjfl5dU88B6oZfiks=");
    private static readonly byte[] B5 = Convert.FromBase64String("4TQXHfUX2uEb5gxzNdRrQvS2k3KuRkBdJjCY+Me+tyzPeXCQxXrzsT1ZCFnhQa5lHTe1p4sZilBQLamJTm59vymJthEy2w11WOKaGhsIZiowm5e+nwweTv864gYVuledSULbUku72WOPbZ071+NJvNx2rFnm41aBHSn5ZUjDcFDUiL86fgAisoqA/vl1GtHMGQdgYtxLmWSV6vbM/Jflf+v82vNCOkOw0iT+BNExR3dVvAp1kIKiGC8SJjGS60c4bkXgmYOAdALjBOZ6ZMkIivCZNCaipcgV6ZFv18HH5sVdLGtVu1tE0fg2m4EZOkcY167yuLHBt9bon2poMX2+85/y4jdBCYZSP6ykmE5CbIFkMWv9+AF1FKy1GC/v1UJNLTksESQiD6xlv9ba74IA+2Isjdi2d24aKqU02q11ZIhssBjOyO2CXU0YQ4lXBv3CXIIjK0N/Vez4+yPtSZIdzztqrUIHGnZe2lojRB0tyexh8ptPtBIzTWqG4vDZTUV6CYqV7dmGKvLG/XIvPRiff6tQSIVxDWhVkZaih1Ha+EywRb2fmI1aUEdlaG/DCHhMkMJWqWID0b13VHBqls694FfL9E0sj7gsrk4xTe65UDF1MP+x/O8uBQgoPUSKSgPjVGkT1ZtoEltKz6K5UJ/AzBvNENeSKWUeAo0ITmjTcPc=");

    private readonly byte[] ambassador = new byte[16];
    private readonly byte[] bright = new byte[16];
    private readonly byte[] seed;

    internal LanControlCrypt(int target, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> key)
    {
        if (nonce.Length != 16 || key.Length != 16)
            throw new ArgumentException("会话密钥长度无效。");
        seed = Convert.FromHexString(target switch
        {
            800 or 900 => "ac078883c83a1fe811463af39ee3e377",
            1000 => "20d66f5904ea7c14e557ffc52e488ac8",
            1000100 => "464687b349ca8ce859c5270f5d7a69d6",
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        });
        bool ps5 = target == 1000100;
        ReadOnlySpan<byte> a =
            target < 1000
                ? Convert.FromHexString("0149879b65398b394b3a8d48c30aef51")
                : (ps5 ? A5 : A4).AsSpan((nonce[0] >> 3) * 16, 16);
        ReadOnlySpan<byte> b =
            target < 1000
                ? Convert.FromHexString("e1ec9c3addbd0885fc0e1d789032c004")
                : (ps5 ? B5 : B4).AsSpan((nonce[7] >> 3) * 16, 16);
        for (int i = 0; i < 16; i++)
        {
            int delta =
                target < 1000 ? -0x27 - i
                : ps5 ? -0x2d - i
                : 0x36 + i;
            ambassador[i] = unchecked((byte)((nonce[i] + delta) ^ a[i]));
            int value =
                target < 1000 ? (key[i] - i + 0x34) ^ b[i]
                : ps5 ? (key[i] + 0x18 + i) ^ b[i]
                : (key[i] ^ b[i]) + 0x21 + i;
            bright[i] = unchecked((byte)(value ^ nonce[i]));
        }
    }

    internal byte[] Transform(ulong counter, ReadOnlySpan<byte> input, bool encrypt)
    {
        Span<byte> ivInput = stackalloc byte[24];
        Span<byte> digest = stackalloc byte[32];
        ambassador.CopyTo(ivInput);
        BinaryPrimitives.WriteUInt64BigEndian(ivInput[16..], counter);
        HMACSHA256.HashData(seed, ivInput, digest);
        using var aes = Aes.Create();
        aes.Key = bright;
        // .NET CFB128 requires whole blocks; discard the unused final segment.
        byte[] padded = new byte[checked(input.Length + 15) & ~15];
        try
        {
            input.CopyTo(padded);
            if (encrypt)
                aes.EncryptCfb(padded, digest[..16], padded, PaddingMode.None, 128);
            else
                aes.DecryptCfb(padded, digest[..16], padded, PaddingMode.None, 128);
            return padded[..input.Length];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(padded);
            CryptographicOperations.ZeroMemory(ivInput);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(ambassador);
        CryptographicOperations.ZeroMemory(bright);
    }
}
