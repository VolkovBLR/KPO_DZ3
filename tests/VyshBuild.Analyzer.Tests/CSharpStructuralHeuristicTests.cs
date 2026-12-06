using System.Text;

public sealed class CSharpStructuralHeuristicTests
{
    private readonly CSharpStructuralHeuristic _heuristic = new();

    [Fact]
    public void RejectsEmptySource()
    {
        var result = _heuristic.Analyze("Empty.cs", []);

        Assert.False(result.Success);
        Assert.Contains("empty", result.Diagnostics[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AcceptsBalancedSourceAndIgnoresDelimitersInCommentsAndStrings()
    {
        const string source = """
            public class Sample
            {
                // }
                public string Value => "{ not a code block }";
            }
            """;

        var result = _heuristic.Analyze("Sample.cs", Encoding.UTF8.GetBytes(source));

        Assert.True(result.Success);
    }

    [Fact]
    public void RejectsMismatchedDelimiters()
    {
        const string source = "public class Sample { ]";

        var result = _heuristic.Analyze("Sample.cs", Encoding.UTF8.GetBytes(source));

        Assert.False(result.Success);
        Assert.Contains("does not match", result.Diagnostics[0]);
    }

    [Fact]
    public void RejectsNonCSharpFiles()
    {
        var result = _heuristic.Analyze("notes.txt", Encoding.UTF8.GetBytes("public class Sample {}"));

        Assert.False(result.Success);
        Assert.Contains(".cs", result.Diagnostics[0]);
    }
}
