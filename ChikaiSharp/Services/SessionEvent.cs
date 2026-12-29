namespace ChikaiSharp.Services;

internal enum SessionEvent
{
    Connected = 1,
    Pin = 2,
    Ended = 3,
    AudioError = 4,
    StartFailed = 5,
    AudioFallback = 6,
    AudioReady = 7,
    Restricted = 8,
    Unrestricted = 9,
    Busy = 10,
    ConnectingData = 12,
    DataReady = 13,
    Canceled = 14,
}