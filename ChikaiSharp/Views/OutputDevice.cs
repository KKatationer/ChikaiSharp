namespace ChikaiSharp.Views;

internal sealed record OutputDevice(string Name, string Label)
{
    public override string ToString() => Label;
}
