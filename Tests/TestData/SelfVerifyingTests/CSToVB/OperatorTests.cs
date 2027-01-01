using System;
using Xunit;

public class OperatorTests
{
    private readonly int _seventeen = 17, _five = 5, _three = 3;
    private readonly byte _200 = 200, _100 = 100;

    [Fact]
    public void IntegerDivisionTruncates()
    {
        int x = _seventeen;
        x /= 2;
        int? nullable = _seventeen;
        Assert.Equal(8, x);
        Assert.Equal(8, nullable / 2);
        Assert.Equal('b', "abcd"[_five / _three]);
        Assert.Equal("3", "" + _seventeen / _five);
        Assert.Equal(8.5, _seventeen / 2.0);
    }

    [Fact]
    public void ULongDivisionDoesNotOverflow()
    {
        ulong? nullable = ulong.MaxValue;
        Assert.Equal(9223372036854775807UL, nullable / 2);
        ulong max = ulong.MaxValue;
        Assert.Equal(9223372036854775807UL, max / 2); // VB would use Long
        max /= 2;
        Assert.Equal(9223372036854775807UL, max);
    }

    [Fact]
    public void OperandsStayTogether()
    {
        // VB's precedence, from high to low: * and /, \, Mod, ..., Not, And, Or, Xor
        Assert.Equal(9, _seventeen / _five * _three);
        Assert.Equal(6, _seventeen % _five * _three);
        Assert.Equal(0, _seventeen % _five / _three);
        Assert.Equal(1.5, _seventeen / _five / 2.0);
        Assert.Equal(20, ~_five + 26);
        Assert.Equal(23, _five ^ _three | _seventeen);
        Assert.Equal(23, _seventeen | _five ^ _three);
        nint native = _three;
        Assert.Equal(9, (int)(_seventeen / _five * native));
        Assert.Equal(7, new int[_five | _three].Length);
        int x = _seventeen;
        x %= _five + _three;
        Assert.Equal(1, x);
    }

    [Fact]
    public void SmallIntegersArePromotedToInt()
    {
        Assert.Equal(300, _200 + _100);
        Assert.Equal(-100, _100 - _200);
        Assert.Equal(20000, _200 * _100);
        Assert.Equal(1600, _200 << 3);
        Assert.Equal(512, (_200 & _100) << 3); // The And must already be an Integer
        Assert.Equal(0, _200 >> 9);
    }
}
