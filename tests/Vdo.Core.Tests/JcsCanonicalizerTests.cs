// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using System.Text;
using Vdo.Core;

namespace Vdo.Core.Tests;

public sealed class JcsCanonicalizerTests
{
    [Fact]
    public void Rfc8785NumberAndLiteralExampleMatches()
    {
        const string input = "{\"numbers\":[333333333.33333329,1E30,4.50,2e-3,0.000000000000000000000000001],\"literals\":[null,true,false]}";
        const string expected = "{\"literals\":[null,true,false],\"numbers\":[333333333.3333333,1e+30,4.5,0.002,1e-27]}";
        AssertCanonical(input, expected);
    }

    [Theory]
    [InlineData("0", "0")]
    [InlineData("-0", "0")]
    [InlineData("1.0", "1")]
    [InlineData("1E30", "1e+30")]
    [InlineData("4.50", "4.5")]
    [InlineData("2e-3", "0.002")]
    [InlineData("1e-27", "1e-27")]
    [InlineData("0.000001", "0.000001")]
    [InlineData("0.0000001", "1e-7")]
    [InlineData("100000000000000000000", "100000000000000000000")]
    [InlineData("1e21", "1e+21")]
    [InlineData("333333333.33333329", "333333333.3333333")]
    [InlineData("5e-324", "5e-324")]
    [InlineData("1.7976931348623157e308", "1.7976931348623157e+308")]
    [InlineData("9007199254740993", "9007199254740992")]
    public void NumbersUseEcmascriptNumberToString(string input, string expected) => AssertCanonical(input, expected);

    [Fact]
    public void PropertyNamesUseUtf16CodeUnitOrder()
    {
        const string input = "{\"ö\":\"b\",\"ä\":\"c\",\"2\":\"d\",\"10\":\"e\",\"1\":\"f\",\"z\":\"a\",\"\\uffff\":\"last\",\"\\ud83d\\ude00\":\"emoji\"}";
        const string expected = "{\"1\":\"f\",\"10\":\"e\",\"2\":\"d\",\"z\":\"a\",\"ä\":\"c\",\"ö\":\"b\",\"😀\":\"emoji\",\"￿\":\"last\"}";
        AssertCanonical(input, expected);
    }

    [Fact]
    public void StringsUseJcsEscapesWithoutAsciiFoldingOrUnicodeNormalisation()
    {
        const string input = "{\"\\u00e5\":\"\\u000f\\n\\\"\\\\\\/\\u20ac\"}";
        const string expected = "{\"å\":\"\\u000f\\n\\\"\\\\/€\"}";
        AssertCanonical(input, expected);
    }

    [Theory]
    [InlineData("{\"x\":1,\"x\":2}")]
    [InlineData("{\"outer\":{\"x\":1,\"x\":2}}")]
    [InlineData("[{\"x\":1,\"x\":2}]")]
    public void DuplicatePropertiesAtAnyDepthAreRejected(string input) =>
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => JcsCanonicalizer.CanonicalizeUtf8(Encoding.UTF8.GetBytes(input)));

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e400")]
    [InlineData("{} {}")]
    [InlineData("{\"x\":\"\\ud800\"}")]
    public void InvalidJsonNumbersTrailingDataAndUnicodeAreRejected(string input) =>
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => JcsCanonicalizer.CanonicalizeUtf8(Encoding.UTF8.GetBytes(input)));

    [Fact]
    public void Utf8BomIsRejected()
    {
        var bytes = new byte[] { 0xef, 0xbb, 0xbf }.Concat(Encoding.UTF8.GetBytes("{}")).ToArray();
        TestVectors.Error(VdoErrorCodes.InvalidObject, () => JcsCanonicalizer.CanonicalizeUtf8(bytes));
    }

    private static void AssertCanonical(string input, string expected)
    {
        var actual = JcsCanonicalizer.CanonicalizeUtf8(Encoding.UTF8.GetBytes(input));
        Assert.Equal(expected, Encoding.UTF8.GetString(actual));
    }
}
