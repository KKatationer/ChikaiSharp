namespace ChikaiSharp.Models;

internal struct ControllerState
{
    internal uint Buttons;
    internal byte L2;
    internal byte R2;
    internal short LeftX;
    internal short LeftY;
    internal short RightX;
    internal short RightY;
    internal ControllerTouch First;
    internal ControllerTouch Second;
    internal float Gx;
    internal float Gy;
    internal float Gz;
    internal float Ax;
    internal float Ay;
    internal float Az;
    internal float X;
    internal float Y;
    internal float Z;
    internal float W;

    internal static ControllerState Idle =>
        new()
        {
            First = new()
            {
                Id = -1
            },
            Second = new()
            {
                Id = -1
            },
            Ay = 1,
            W = 1,
        };
}