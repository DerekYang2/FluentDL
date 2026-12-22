using FluentDL.Core.Matching;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class ReleaseMatchTests
{
    [TestMethod]
    [DataRow("Random Access Memories", "Random Access Memories (10th Anniversary Edition)", true)]
    [DataRow("Get Lucky", "Get Lucky (Radio Edit - feat. Pharrell Williams and Nile Rodgers)", true)]
    [DataRow("I Am... Sasha Fierce", "I AM...SASHA FIERCE", true)]
    [DataRow("Don't Smile at Me", "Don\u2019t Smile at Me (Deluxe)", true)]
    [DataRow("21", "Top Hits 2021", false)]
    [DataRow("Get Lucky", "Hits of 2013: Get Lucky & More", false)]
    [DataRow("Random Access Memories", "", false)]
    public void AlbumNamesMatchWhenOneStartsWithTheOther(string wanted, string candidate, bool matches) =>
        Assert.AreEqual(matches, ReleaseMatch.AlbumNamesMatch(wanted, candidate));

    [TestMethod]
    public void CompilationDetectionUsesAlbumArtistIdentityAndReleaseType()
    {
        Assert.IsTrue(ReleaseMatch.IsCompilation("Various Artists", "The Lumineers"));
        Assert.IsTrue(ReleaseMatch.IsCompilation("\u7fa4\u661f", "The Lumineers"));
        Assert.IsTrue(ReleaseMatch.IsCompilation("Hits Label", "The Lumineers"));
        Assert.IsTrue(ReleaseMatch.IsCompilation("The Lumineers", "The Lumineers", "compilation"));
        Assert.IsFalse(ReleaseMatch.IsCompilation("The Lumineers", "The Lumineers"));
        Assert.IsFalse(ReleaseMatch.IsCompilation("The Lumineers", "The Lumineers, Wesley Schultz"));
        Assert.IsFalse(ReleaseMatch.IsCompilation(null, "The Lumineers"));
        Assert.IsFalse(ReleaseMatch.IsCompilation("Some Artist", null));
    }

    [TestMethod]
    public void OwnReleaseOnNamedAlbumBeatsOwnReleaseThenCompilations()
    {
        var ownNamed = ReleaseMatch.Key("Album", "Album (Deluxe Edition)", "Artist", "Artist");
        var ownOther = ReleaseMatch.Key("Album", "Other Album", "Artist", "Artist");
        var compilationNamed = ReleaseMatch.Key("Album", "Album", "Various Artists", "Artist");
        var compilationOther = ReleaseMatch.Key("Album", "Other Album", "Various Artists", "Artist");

        Assert.IsTrue(ownNamed.CompareTo(ownOther) < 0);
        Assert.IsTrue(ownOther.CompareTo(compilationNamed) < 0);
        Assert.IsTrue(compilationNamed.CompareTo(compilationOther) < 0);
    }

    [TestMethod]
    public void OfficialAndStandardReleaseTypesWinTiesWithinATier()
    {
        var official = ReleaseMatch.Key("Album", "Album", "Artist", "Artist", releaseType: "album", official: true);
        var unofficial = ReleaseMatch.Key("Album", "Album", "Artist", "Artist", releaseType: "album", official: false);
        var live = ReleaseMatch.Key("Album", "Album", "Artist", "Artist", releaseType: "live");
        var studio = ReleaseMatch.Key("Album", "Album", "Artist", "Artist", releaseType: "album");

        Assert.IsTrue(official.CompareTo(unofficial) < 0);
        Assert.IsTrue(studio.CompareTo(live) < 0);
    }

    [TestMethod]
    public void TrackCreditedToTheSourceArtistBeatsAnotherArtistInTheSameTier()
    {
        var matching = ReleaseMatch.Key("Album", "Album", "Various Artists", "Artist", sourceArtists: "Artist");
        var other = ReleaseMatch.Key("Album", "Album", "Various Artists", "Cover Band", sourceArtists: "Artist");

        Assert.IsTrue(matching.CompareTo(other) < 0);
        Assert.AreEqual(0, ReleaseMatch.TrackArtistRank(null, "Artist"));
        Assert.AreEqual(0, ReleaseMatch.TrackArtistRank("Artist, Guest", "Artist"));
        Assert.AreEqual(1, ReleaseMatch.TrackArtistRank("Artist", "Cover Band"));
    }
}
