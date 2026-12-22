namespace ClubPortableLinker.Tests;

internal sealed class FakeTrace(string[] written) : IProgramTrace
{
    public IReadOnlyList<string> Stop(IReadOnlyCollection<string> programFolders) => written;
    public void Dispose() { }
}
