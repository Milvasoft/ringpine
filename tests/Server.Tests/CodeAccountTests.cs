using LogServer.Sources;

namespace Server.Tests;

public class CodeAccountTests
{
    [Theory]
    [InlineData("azure", "contoso", "https://dev.azure.com/contoso")]
    [InlineData("azure", "https://dev.azure.com/contoso/Shop/_git/Shop.Api", "https://dev.azure.com/contoso")]
    [InlineData("azure", "https://contoso.visualstudio.com/Shop", "https://contoso.visualstudio.com")]
    [InlineData("azure", "https://git.example.com/tfs/Main/Shop/_git/Api", "https://git.example.com/tfs/Main")]
    [InlineData("azure", "https://git.example.com/tfs/Main", "https://git.example.com/tfs/Main")]
    [InlineData("github", "github.com/contoso/shop", "https://github.com/contoso")]
    [InlineData("gitlab", "contoso/team", "https://gitlab.com/contoso/team")]
    [InlineData("gitlab", "https://gitlab.com/groups/contoso/-/settings", "https://gitlab.com/contoso")]
    [InlineData("bitbucket", "https://bitbucket.org/contoso/", "https://bitbucket.org/contoso")]
    public void The_account_is_cut_out_of_any_address(string kind, string typed, string url) => Assert.Equal(url, CodeReader.AccountUrl(kind, typed));

    [Theory]
    [InlineData("github", "")]
    [InlineData("github", "https://github.com")]
    [InlineData("azure", "https://dev.azure.com")]
    [InlineData("gitlab", "https://user:pass@gitlab.com/a")]
    [InlineData("azure", "https://dev.azure.com/a?b=c")]
    public void An_address_without_an_account_is_refused(string kind, string typed) => Assert.Throws<ArgumentException>(() => CodeReader.AccountUrl(kind, typed));

    private static HostRepo R(string group, string name) => new(name, group, $"https://dev.azure.com/contoso/{group}/_git/{name}", "main");

    [Theory]
    [InlineData("shop-api", "Shop.Api")]
    [InlineData("shop-worker", "")] // Shop.Api, Shop.Web ve Shop.Mobile arasında seçim yapılamaz
    [InlineData("shop-hub-api", "ShopHub")]
    [InlineData("invoicing-api", "Invoicing")]
    [InlineData("InvoicingWorker", "Invoicing")]
    [InlineData("paydesk-api", "Pay-Desk")]
    [InlineData("booking-api", "Booking.Backend")]
    [InlineData("parcel-app", "parcel-webapp")] // proje adındaki "App" parcel-api'yi arayüz yapmaz
    [InlineData("parcel-hub-app", "parcel-hub-app")]
    [InlineData("courier-worker-test-01", "courier-worker-api")]
    [InlineData("api", "")]
    [InlineData("postgres", "")]
    public void Services_find_their_repository_by_name_or_stay_open(string service, string repo) =>
        Assert.Equal(repo, CodeMatch.Best(service, [R("Shop", "Shop.Api"), R("Shop", "Shop.Web"), R("Shop", "Shop.Mobile"), R("Shop", "ShopHub"), R("Billing", "Invoicing"), R("Billing", "Pay-Desk"), R("Booking", "Booking.Backend"), R("Booking", "Booking.Web"), R("Tools", "api"),
            R("Courier", "Courier"), R("Courier", "courier-api"), R("Courier", "courier-worker-api"), R("ParcelApp", "parcel-api"), R("ParcelApp", "parcel-worker-api"), R("ParcelApp", "parcel-hub-api"), R("ParcelApp", "parcel-hub-app"), R("ParcelApp", "parcel-mobile-app"), R("ParcelApp", "parcel-tv-app"), R("ParcelApp", "parcel-webapp")]).Sure?.Name ?? "");

    [Fact]
    public void A_pipeline_is_suggested_for_the_services_and_place_in_its_name()
    {
        SeenService api = new("", "shop-api", ["prod"], ""), web = new("", "shop-web", ["prod"], "");
        var (services, env, on) = CodeMatch.Suggest("Shop Web PROD", false, [api, web]);
        Assert.Equal(["shop-web"], services);
        Assert.Equal(("prod", true), (env, on));
        Assert.False(CodeMatch.Suggest("Shop TEST", false, [api, web]).On); // bu sunucuya test logu gelmiyor
        Assert.False(CodeMatch.Suggest("Unit checks", false, [api]).On);
        // CI ve CD ayrı pipeline'larsa yalnızca CD deploy'dur; paket yayını hiç değildir
        SeenService[] live = [new("", "shop-api", ["prod"], "")], trial = [new("", "shop-api", ["test"], "")];
        Assert.True(CodeMatch.Suggest("CD-PROD-shop-api", false, live).On);
        Assert.False(CodeMatch.Suggest("CI-PROD-shop-api", false, live).On);
        Assert.False(CodeMatch.Suggest("CI - Build & Test", false, trial).On);
        Assert.False(CodeMatch.Suggest("shop-api-nuget-publish", false, live).On);
        Assert.False(CodeMatch.Suggest("SDK NuGet Publish", true, live).On);
        Assert.True(CodeMatch.Suggest("Build and deploy", false, live).On);
        Assert.True(CodeMatch.Suggest("shop-api-ci", true, live).On); // tek pipeline: deploy da onun işidir
        (services, _, on) = CodeMatch.Suggest("Shop", true, [api, web]);
        Assert.Equal((2, true), (services.Length, on));
        Assert.Equal("", CodeMatch.Suggest("Deploy", true, [new("", "shop-api", ["prod", "test"], "")]).Env); // hangisi olduğu bilinmiyor
    }
}
