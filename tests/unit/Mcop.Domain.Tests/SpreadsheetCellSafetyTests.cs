using Mcop.Domain;

namespace Mcop.Domain.Tests;

public sealed class SpreadsheetCellSafetyTests
{
    [Theory]
    [InlineData("=1+1")]
    [InlineData("\t=1+1")]
    [InlineData("\uFEFF=1+1")]
    [InlineData("\u00A0=1+1")]
    [InlineData("\u200B=1+1")]
    [InlineData(" \t@SUM(1,1)")]
    public void NeutralizeFormula_PrefixesDangerousMarkerAfterIgnorableCharacters(string value)
    {
        Assert.Equal($"'{value}", SpreadsheetCellSafety.NeutralizeFormula(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ordinary text")]
    [InlineData("  ordinary text")]
    [InlineData("'already literal")]
    public void NeutralizeFormula_PreservesLiteralText(string value)
    {
        Assert.Equal(value, SpreadsheetCellSafety.NeutralizeFormula(value));
    }
}
