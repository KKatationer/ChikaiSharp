// SPDX-License-Identifier: LicenseRef-AGPL-3.0-only-OpenSSL

namespace ChikaiSharp.Services;

internal sealed class KeyframeRecovery
{
    internal enum Action
    {
        Pass,
        Request,
        Skip,
    }

    private bool waiting;
    private long nextRetry;

    internal Action Update(bool damaged, bool intra, long now)
    {
        if (intra)
            waiting = false;
        if (!waiting && !damaged)
            return Action.Pass;
        if (waiting && now < nextRetry)
            return Action.Skip;
        waiting = true;
        nextRetry = now + 1000;
        return Action.Request;
    }
}
