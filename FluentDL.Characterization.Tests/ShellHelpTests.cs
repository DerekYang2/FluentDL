using FluentDL.Views;

namespace FluentDL.Characterization.Tests;

[TestClass]
public class ShellHelpTests
{
    [TestMethod]
    public void HelpUsesTheProjectDocsOverHttps()
    {
        Assert.AreEqual("https", ShellPage.HelpUri.Scheme);
        Assert.AreEqual("derekyang2.github.io", ShellPage.HelpUri.Host);
        Assert.AreEqual("/FluentDL/", ShellPage.HelpUri.AbsolutePath);
        Assert.AreEqual(string.Empty, ShellPage.HelpUri.Query);
    }
}
