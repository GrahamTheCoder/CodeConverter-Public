using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

public class LocalFunctionTests
{
    [Fact]
    public void UsedBeforeItsDeclaration()
    {
        int start = 10;
        Assert.Equal(13, Total(3)); // VB must declare both variables holding the functions before this line, Next first
        int Total(int n) => start + Next(n);
        int Next(int n) { return Enumerable.Range(0, n).Sum(); }
    }

    [Fact]
    public void UsedAfterJump()
    {
        Assert.Equal("failed", Parse(null));
        static string Parse(string s)
        {
            if (s == null) goto fail; // VB must declare the variable holding the function before this line
            return Result("parsed");
            fail: return Result("failed");
            string Result(string result) => result;
        }
    }

    [Fact]
    public void ChangesCapturedVariable()
    {
        int count = 0;
        static int Twice(int count) => count * 2; // VB doesn't allow the parameter to hide the local
        void Add(int n) => count += n;
        Add(Twice(2));
        Add(n: 1); // The VB delegate's parameter has another name
        Assert.Equal(5, count);
        Assert.Equal("{ count = 5 }", new { count }.ToString()); // So it's the parameter of Twice that needs another name
    }

    [Fact]
    public void Recursive()
    {
        int Factorial(int n) => n <= 1 ? 1 : n * Factorial(n - 1);
        Assert.Equal(120, Factorial(5));
    }

    [Fact]
    public void Iterator()
    {
        IEnumerable<int> One() { yield return 1; }
        Assert.Equal(new[] { 1 }, One());
    }

    [Fact]
    public void AsDelegate()
    {
        bool IsBig(int n) => n > 2;
        Func<int, bool> isBig = IsBig;
        Assert.True(isBig(3));
        Assert.Equal(1, new List<int> { 1, 3 }.FindAll(IsBig).Count); // Needs a Predicate, not the Func that VB has
        Assert.Equal("IsBig", nameof(IsBig));
    }

    [Fact]
    public void NamesThatDifferInCase()
    {
        int total = 2;
        int Total() => total + 1;
        Assert.Equal(3, Total());
    }

    [Fact]
    public void Throws()
    {
        void Fail() => throw new InvalidOperationException();
        Assert.Throws<InvalidOperationException>(Fail);
    }

    [Fact]
    public void OutVariableOfNestedFunction()
    {
        bool IsOne(string s) => int.TryParse(s, out var n) && n == 1; // n must only be declared within the VB lambda
        Func<string, bool> isTwo = s => int.TryParse(s, out var m) && m == 2;
        Assert.True(IsOne("1") && isTwo("2"));
        Action fail = () => throw new Exception(int.TryParse("3", out var k) ? "got " + k : "");
        Assert.Equal("got 3", Assert.Throws<Exception>(fail).Message);
    }
}
