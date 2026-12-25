// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL
namespace ChikaiSharp.Services;

internal static class ControlCommands
{
    // These are UI actions, not wire message numbers.
    internal enum Command
    {
        Initialize,
        Home,
        Standby,
        ConnectMic,
        MuteMic,
        UnmuteMic,
    }

    [Flags]
    internal enum Features
    {
        None = 0,
        DualSense = 1,
        Keyboard = 2,
    }

    private readonly record struct Message(ushort Type, byte[] Payload);

    private static readonly Message[] Pad =
    [
        new(0x13, [0, 0x40, 0]),
        new(0x11, [0xa0, 0xab, 0x51, 0xbd, 0xd1, 0x7e, 0, 0, 0xff, 0xff, 0xff, 0xff, 0xff, 0, 0, 0]),
    ];
    private static readonly Message[] Keyboard =
    [
        new(0x0d, [0, 0, 0, 1, 0, 0, 5, 0xae, 0, 0, 0, 0, 0, 0, 0, 0]),
        new(0x20, [1]),
    ];
    private static readonly Message Mute = new Message(0x36, [0, 1, 1, 89]);
    private static readonly Message Unmute = new Message(0x36, [0, 1, 0, 89]);
    private static readonly Message Home = new Message(0x14, [0, 0xff, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
    private static readonly Message Standby = new Message(0x50, []);
    private static readonly Message ConnectMic = new Message(0x30, [0, 0]);

    // Keep the two separate mute messages from the console's startup sequence.
    private static readonly Message[] Startup = [Mute, Mute, new(0x910, [0, 0, 0, 0])];

    internal static int Write(Command command, Features features, int index, Span<byte> destination, out int type, out int length)
    {
        type = length = 0;
        if (index < 0 || (features & ~(Features.DualSense | Features.Keyboard)) != 0)
            throw new ArgumentOutOfRangeException(nameof(index));
        Message message;
        if (command == Command.Initialize)
        {
            int padCount = (features & Features.DualSense) != 0 ? Pad.Length : 0;
            int keyboardCount = (features & Features.Keyboard) != 0 ? Keyboard.Length : 0;
            int start = padCount + keyboardCount;
            if (index == start + Startup.Length)
                return 0;
            if (index > start + Startup.Length)
                throw new ArgumentOutOfRangeException(nameof(index));
            message =
                index < padCount ? Pad[index]
                : index < start ? Keyboard[index - padCount]
                : Startup[index - start];
        }
        else
        {
            if (index != 0 || features != Features.None)
                throw new ArgumentException("无效的控制命令参数。");
            message = command switch
            {
                Command.Home => Home,
                Command.Standby => Standby,
                Command.ConnectMic => ConnectMic,
                Command.MuteMic => Mute,
                Command.UnmuteMic => Unmute,
                _ => throw new ArgumentOutOfRangeException(nameof(command)),
            };
        }
        message.Payload.AsSpan().CopyTo(destination);
        type = message.Type;
        length = message.Payload.Length;
        return 1;
    }
}
