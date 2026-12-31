using ChikaiSharp.Models;
using System.Buffers.Binary;
using System.Numerics;

namespace ChikaiSharp.Services;

internal sealed class PadMotion
{
    private static readonly Quaternion Basis = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2);

    private Quaternion q = Basis;
    private Vector3 real = Vector3.UnitY;
    private Vector3 zero;
    private Vector3 gyroBias = Vector3.Zero;
    private Vector3 accelBias = Vector3.Zero;
    private Vector3 gyroScale = new(MathF.PI / (180 * 16));
    private Vector3 accelScale = new(1f / 8192);
    private uint previous;
    private int samples;

    internal PadMotion(byte[]? calibration)
    {
        if (calibration == null)
            return;

        var c = calibration.AsSpan();
        int speed = S(c, 19) + S(c, 21);
        for (int i = 0; i < 3; i++)
        {
            int bias = S(c, 1 + i * 2);
            int span = Math.Abs(S(c, 7 + 4 * i) - bias) + Math.Abs(S(c, 9 + 4 * i) - bias);
            if (speed > 0 && span > 0 && (float)speed / span is > 0.03f and < 0.1f)
            {
                gyroBias[i] = bias;
                gyroScale[i] = MathF.PI / 180 * speed / span;
            }

            var high = S(c, 23 + i * 4);
            var low = S(c, 25 + i * 4);
            if (high - low is > 12000 and < 20000)
            {
                accelBias[i] = (high + low) * 0.5f;
                accelScale[i] = 2f / (high - low);
            }
        }
    }

    private static int S(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadInt16LittleEndian(bytes[offset..]);

    private static Vector3 Vector(ReadOnlySpan<byte> bytes) => new(S(bytes, 0), S(bytes, 2), S(bytes, 4));

    private void Integrate(Vector3 gyro, Vector3 accel, float dt)
    {
        var rate = q * new Quaternion(gyro, 0) * 0.5f;
        if (accel.LengthSquared() > 0)
        {
            var f = Vector3.Transform(Vector3.UnitZ, Quaternion.Conjugate(q)) - Vector3.Normalize(accel);
            var gradient = new Quaternion(
                q.Z * f.X + q.W * f.Y - 2 * q.X * f.Z,
                -q.W * f.X + q.Z * f.Y - 2 * q.Y * f.Z,
                q.X * f.X + q.Y * f.Y,
                -q.Y * f.X + q.X * f.Y);
            if (gradient.LengthSquared() > 0.00000025f)
                rate -= Quaternion.Normalize(gradient) * (samples < 30 ? 20f : 0.05f);
        }

        static float Fuzz(float a, float b) => MathF.Abs(b - a) switch
        {
            < 0.00035f => a,
            < 0.0007f => a + (b - a) * 0.25f,
            < 0.0014f => a + (b - a) * 0.4f,
            _ => b,
        };

        var next = Quaternion.Normalize(q + rate * dt);
        q = new(Fuzz(q.X, next.X), Fuzz(q.Y, next.Y), Fuzz(q.Z, next.Z), Fuzz(q.W, next.W));
    }

    internal void Reset()
    {
        zero = real - Vector3.UnitY;
        samples = 0;
        q = Basis;
    }

    internal void Sample(ReadOnlySpan<byte> data, ref ControllerState state)
    {
        var gyro = (Vector(data) - gyroBias) * gyroScale;
        real = (Vector(data[6..]) - accelBias) * accelScale;
        var accel = real - zero;
        uint timestamp = BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        float dt = unchecked(timestamp - previous) / 3_000_000f;
        previous = timestamp;
        if (++samples > 1 && dt is > 0 and < 0.1f)
            Integrate(gyro, accel, dt);

        Quaternion orientation = Quaternion.Conjugate(Basis) * q;
        (state.Gx, state.Gy, state.Gz) = (gyro.X, gyro.Y, gyro.Z);
        (state.Ax, state.Ay, state.Az) = (accel.X, accel.Y, accel.Z);
        (state.X, state.Y, state.Z, state.W) = (orientation.X, orientation.Y, orientation.Z, orientation.W);
    }
}