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
        Assert.Equal(16, Total(3)); // VB must declare both variables holding the functions before this line, Next first
        int Total(int n) => n == 0 ? start : n + Next(n);
        int Next(int n) { return Enumerable.Range(0, n).Sum(); }
    }

    [Fact]
    public void ChangesCapturedVariable()
    {
        int count = 0;
        static int Twice(int n) => n * 2;
        void Add(int n) => count += n;
        Add(Twice(2));
        Add(1);
        Assert.Equal(5, count);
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
    }
}
