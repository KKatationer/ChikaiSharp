// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL

namespace ChikaiSharp.Models;

internal record LanAv(bool Video, bool Haptics, ushort PacketIndex, ushort FrameIndex, int UnitIndex, int Total, int Fec, int Codec, int Profile, byte[] Data);
