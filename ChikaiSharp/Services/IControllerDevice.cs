namespace ChikaiSharp.Services;

internal interface IControllerDevice
{
    bool TryOpen();

    bool Update(long now);

    void Disconnect();
}