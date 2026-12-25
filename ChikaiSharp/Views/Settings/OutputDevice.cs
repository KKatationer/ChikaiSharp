namespace ChikaiSharp.Views.Settings;

internal sealed record OutputDevice(string Name, string Label)
{
    public override string ToString() => Label;
}
