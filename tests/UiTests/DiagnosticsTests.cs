namespace OsNet.Ui.Tests;

public class DiagnosticsTests
{
    [Fact]
    public void DiagnosticsKeepTheirOrderAndNameTheirLocation()
    {
        var diagnostics = new Diagnostics();
        diagnostics.Warn(new SourceLocation("panel.css", 3, 5), "'box-shadow' is outside the supported subset");
        diagnostics.Error(new SourceLocation("panel.html", 12, 1), "</div> closes <span>");
        Assert.Equal(2, diagnostics.Count);
        Assert.Equal(1, diagnostics.Errors);
        Assert.Equal("panel.css:3:5: warning: 'box-shadow' is outside the supported subset", diagnostics[0].ToString());
        Assert.Equal("panel.html:12:1: error: </div> closes <span>", diagnostics[1].ToString());
    }
}
