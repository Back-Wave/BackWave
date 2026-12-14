namespace BackWave.Agents.Simulation;

public sealed class ProgramTests
{
    [Theory]
    [InlineData("sweep", "5", "1")]
    [InlineData("sweep", "-1", "3")]
    [InlineData("sweep", "1", "18446744073709551616")]
    [InlineData("minimize", "seven")]
    [InlineData("minimize", "1", "--budget", "0")]
    [InlineData("coverage", "9", "2")]
    public async Task AnArgumentOutOfRange_ExitsWithTheUsage(params string[] args)
        => Assert.Equal(2, await Program.Main(args));

    [Fact]
    public async Task ASweepThatEndsAtTheLargestSeed_RunsItAndStops()
        => Assert.InRange(await Program.Main(["sweep", "18446744073709551615", "18446744073709551615"]), 0, 1);
}
