namespace NetAnything.Tests;

/// <summary>coverage tells which routes of an http app, or which public members of a library, no step reaches.</summary>
public class CoverageTests
{
    private const string Program = """
        var builder = WebApplication.CreateBuilder(args);
        var app = builder.Build();
        app.MapGet("/", () => "home");
        app.MapGet("/items", () => "items");
        app.MapPost("/items", () => "added");
        app.MapDelete("/items/{id:int}", (int id) => "gone");
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/orders/{id}", (int id) => "order");
        var v2 = api.MapGroup("v2");
        v2.MapPut("/stock", () => "");
        app.MapMethods("/me", new[] { "GET", "HEAD" }, () => "me");
        app.MapGet(Paths.Boom, () => "boom");
        app.MapReports();
        app.Run();

        public static class Reports
        {
            public static void MapReports(this IEndpointRouteBuilder routes)
            {
                routes.MapGet("/orders/{id:int}", (int id) => "order");
                routes.MapGet("/daily", () => "report");
            }
        }
        """;

    private const string Controllers = """
        [ApiController]
        [Route("api/[controller]")]
        public abstract class ApiBase : ControllerBase
        {
        }

        public class StockController : ApiBase
        {
            [HttpGet]
            public string All() => "";

            [HttpGet("{id}")]
            public string One(int id) => "";

            [HttpPost("/reset")]
            public string Reset() => "";

            [NonAction]
            public void Helper()
            {
            }
        }

        public class HomeController : Controller
        {
            public IActionResult Index() => View();

            public IActionResult Privacy() => View();

            [HttpPost]
            public async Task<IActionResult> ContactAsync() => View();
        }
        """;

    private static TargetRepo RepoWithSource(string? steps = null)
    {
        var repo = new TargetRepo();
        repo.Write("app/Program.cs", Program);
        repo.Write("app/Controllers.cs", Controllers);
        repo.Write("app/Pages/Basket/Index.cshtml", "@page\n@model BasketModel\n<h1>Basket</h1>\n");
        repo.Write("app/Pages/Basket/Index.cshtml.cs", """
            public class BasketModel : PageModel
            {
                public void OnGet() { }
                public async Task OnPostAsync() { }
                public async Task OnPostRemoveAsync(int id) { }
            }
            """);
        repo.Write("app/Pages/About.cshtml", "@page \"/about-us\"\n<h1>About</h1>\n");
        repo.Write("app/Views/Home/Index.cshtml", "<h1>Not a page</h1>\n");
        repo.Write("tests/App.Tests/App.Tests.csproj", """<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" Version="2.9.0" /></ItemGroup></Project>""");
        repo.Write("tests/App.Tests/Helper.cs", """public static class Helper { public static void Add(WebApplication app) => app.MapGet("/test-only", () => ""); }""");
        if (steps is not null)
        {
            repo.Write(".netanything/requests.json", steps);
        }

        repo.Commit("source");
        return repo;
    }

    [Theory]
    [InlineData("GET", "/items", "GET", "/items", true)]
    [InlineData("GET", "/items", "get", "/Items/?page=2", true)]
    [InlineData("GET", "/items", "HEAD", "/items", true)]
    [InlineData("GET", "/items", "POST", "/items", false)]
    [InlineData(null, "/items", "PATCH", "/items", true)]
    [InlineData("GET", "/items/{id}", "GET", "/items/7", true)]
    [InlineData("GET", "/items/{id}", "GET", "/items", false)]
    [InlineData("GET", "/items/{id}", "GET", "/items/7/parts", false)]
    [InlineData("GET", "/items/{id?}", "GET", "/items", true)]
    [InlineData("GET", "/items/{id:int?}", "GET", "/items", true)]
    [InlineData("GET", "/{controller=Home}/{action=Index}", "GET", "/", true)]
    [InlineData("GET", "/items/{id:int}", "GET", "/items/7", true)]
    [InlineData("GET", "/items/{id:int}", "GET", "/items/new", false)]
    [InlineData("GET", "/items/{id:int}", "GET", "/items/{{created}}", true)]
    [InlineData("GET", "/Order/MyOrders", "GET", "/order/my-orders", true)]
    [InlineData("GET", "/items/{id:int}", "GET", "/items/-", false)]
    [InlineData("GET", "/files/{*path}", "GET", "/files/a/b/c.txt", true)]
    [InlineData("GET", "/files/{*path}", "GET", "/files", true)]
    [InlineData("GET", "/report-{year}.csv", "GET", "/report-2024.csv", true)]
    [InlineData("GET", "/report-{year}.csv", "GET", "/report-2024.pdf", false)]
    public void A_route_serves_the_paths_its_template_takes(string? verb, string pattern, string method, string path, bool served)
    {
        Assert.Equal(served, new Route(verb, [pattern], "x").Serves(method, path));
    }

    [Fact]
    public void A_route_of_a_builder_handed_in_from_elsewhere_serves_any_path_that_ends_like_it()
    {
        var route = new Route("GET", ["/daily"], "x", AnyPrefix: true);

        Assert.True(route.Serves("GET", "/daily"));
        Assert.True(route.Serves("GET", "/reports/daily"));
        Assert.False(route.Serves("GET", "/daily/more"));
    }

    [Fact]
    public void A_named_page_handler_is_reached_only_by_its_name()
    {
        var route = new Route("POST", ["/Basket"], "x", Handler: "Remove");

        Assert.True(route.Serves("POST", "/Basket?id=3&handler=remove"));
        Assert.False(route.Serves("POST", "/Basket"));
    }

    [Fact]
    public void The_routes_of_an_app_are_read_from_its_source()
    {
        using var repo = RepoWithSource();

        var found = Routes.Find(repo.Path, folder: null);

        Assert.Equal(
            [
                "GET    /",
                "GET    /about-us",
                "GET    /api/orders/{id}",
                "GET    /api/Stock",
                "GET    /api/Stock/{id}",
                "PUT    /api/v2/stock",
                "GET    /Basket",
                "POST   /Basket",
                "POST   /Basket?handler=Remove",
                "GET    .../daily",
                "POST   /Home/Contact/{id?}",
                "ANY    /Home/Index/{id?}",
                "ANY    /Home/Privacy/{id?}",
                "GET    /items",
                "POST   /items",
                "DELETE /items/{id:int}",
                "GET    /me",
                "HEAD   /me",
                "GET    .../orders/{id:int}",
                "POST   /reset",
            ],
            found.Routes.Select(route => route.Display));
        Assert.Equal(["app/Program.cs:12"], found.Unreadable);
    }

    [Fact]
    public void A_route_the_source_cannot_place_is_not_counted_as_reached_by_everything()
    {
        using var repo = new TargetRepo();
        repo.Write("app/Program.cs", """
            var builder = WebApplication.CreateBuilder(args);
            var app = builder.Build();
            app.UseEndpoints(endpoints => endpoints.MapGet("/classic", () => ""));
            app.MapGroup("/todos").MapTodos();
            var admin = app.MapAdminGroup();
            admin.MapGet("/users", () => "");
            app.Run();

            public static class Todos
            {
                public static void MapTodos(this RouteGroupBuilder group)
                {
                    group.MapGet("/", () => "");
                    group.MapGet("/{id}", (int id) => "");
                    group.MapGet("/done", () => "");
                }
            }
            """);
        repo.Commit("source");

        var found = Routes.Find(repo.Path, folder: null);

        Assert.Equal(["GET    .../done", "GET    .../users", "GET    /classic"], found.Routes.Select(route => route.Display).Order(StringComparer.Ordinal));
        Assert.Equal(["app/Program.cs:13", "app/Program.cs:14"], found.Unreadable);
    }

    [Fact]
    public void A_controller_in_parts_keeps_its_route_and_only_its_actions_are_routes()
    {
        using var repo = new TargetRepo();
        repo.Write("app/OrdersController.cs", """
            [Route("api/orders")]
            public partial class OrdersController : ControllerBase
            {
                [HttpGet]
                public string All() => "";

                public override void OnActionExecuting(ActionExecutingContext context) { }

                public void Dispose() { }
            }
            """);
        repo.Write("app/OrdersController.Details.cs", """
            public partial class OrdersController
            {
                [HttpGet("{id}")]
                public string One(int id) => "";
            }

            public class Finder<T> : ControllerBase
            {
                public string Find() => "";
            }
            """);
        repo.Write("app/Pages/Contact.cshtml", "@page\n<form method=post></form>\n");
        repo.Write("app/Pages/Contact.cshtml.cs", "public class ContactModel : PageModel { public void OnPost() { } }");
        repo.Commit("source");

        var found = Routes.Find(repo.Path, folder: null);

        Assert.Equal(["GET    /api/orders", "GET    /api/orders/{id}", "GET    /Contact", "POST   /Contact"], found.Routes.Select(route => route.Display));
    }

    [Fact]
    public void Two_controllers_with_one_name_are_not_one_controller()
    {
        using var repo = new TargetRepo();
        repo.Write("app/Controllers/HomeController.cs", """
            namespace Shop.Controllers;

            public class HomeController : Controller
            {
                public IActionResult Index() => View();
            }
            """);
        repo.Write("app/Areas/Admin/Controllers/HomeController.cs", """
            namespace Shop.Areas.Admin.Controllers;

            [Area("Admin")]
            [Route("admin/[controller]")]
            public class HomeController : Controller
            {
                [HttpGet("users")]
                public IActionResult Users() => View();
            }
            """);
        repo.Write("app/Controllers/StockController.cs", """
            namespace Shop.Controllers;

            partial class StockController
            {
                [HttpGet("low")]
                public string Low() => "";
            }

            [Route("stock")]
            public partial class StockController : ControllerBase
            {
            }
            """);
        repo.Commit("source");

        var found = Routes.Find(repo.Path, folder: null);

        Assert.Equal(["GET    /admin/Home/users", "GET    /stock/low"], found.Routes.Where(route => !route.Conventional).Select(route => route.Display));
        Assert.Contains(found.Routes, route => route.Conventional && route.Serves("GET", "/"));
        Assert.DoesNotContain(found.Routes, route => route.Conventional && route.Serves("GET", "/Admin/Home/Index"));
    }

    [Fact]
    public async Task Coverage_lists_the_routes_no_step_reaches()
    {
        using var repo = RepoWithSource();

        var (exitCode, output) = await repo.Run("", "coverage");

        Assert.True(exitCode == 0, output);
        // The steps of the repo: / (also the home page of MVC), /items by GET and POST, /orders/1 and /orders/9, /me, /boom.
        Assert.Contains("6 of 20 routes found in the source are reached by a step.", output);
        Assert.Contains("  DELETE /items/{id:int}         app/Program.cs:6", output);
        Assert.Contains("  POST   /Basket?handler=Remove  app/Pages/Basket/Index.cshtml", output);
        Assert.DoesNotContain("  GET    /items ", output);
        Assert.DoesNotContain(".../orders/{id:int}  ", output);
        Assert.DoesNotContain("test-only", output);
        Assert.Contains("  boom: GET /boom", output);
        Assert.Contains("note: 1 more route is not counted, because the source does not say where it is served", output);
        Assert.Contains("): app/Program.cs:12", output);
    }

    [Fact]
    public async Task Coverage_reads_only_the_folder_it_is_given()
    {
        using var repo = RepoWithSource();
        repo.Write("other/Program.cs", """var app = WebApplication.Create(args); app.MapGet("/other", () => ""); app.Run();""");
        repo.Commit("another app");

        var (_, all) = await repo.Run("", "coverage");
        var (exitCode, limited) = await repo.Run("", "coverage", "--in", "app");

        Assert.True(exitCode == 0, limited);
        Assert.Contains("/other", all);
        Assert.DoesNotContain("/other", limited);
    }

    [Fact]
    public async Task Coverage_fails_when_the_source_shows_no_route()
    {
        using var repo = new TargetRepo();

        var (exitCode, output) = await repo.Run("", "coverage");

        Assert.Equal(1, exitCode);
        Assert.Contains("FAIL: no route was found in the C# source.", output);
    }

    [Fact]
    public async Task Coverage_of_a_library_lists_the_public_members_no_step_calls()
    {
        using var repo = new TargetRepo();
        var library = Path.Combine(AppContext.BaseDirectory, "fixture-library", "net8.0", "NetAnything.FixtureLibrary.dll").Replace("\\", "/");
        repo.Write(".netanything/config.json", $$"""
            {
              "kind": "library",
              "build": { "command": "dotnet", "args": ["--version"] },
              "assembly": "{{library}}",
              "stepTimeoutSeconds": 20
            }
            """);
        repo.Write(".netanything/requests.json", """
            [
              { "id": "slug", "call": "Shop.Lib.Text.Slug", "args": ["Big Red Mug"] },
              { "id": "cart", "new": "Shop.Lib.Cart", "args": ["ana"], "save": "cart" },
              { "id": "add", "on": "cart", "call": "Add", "args": ["mug", 2] },
              { "id": "items", "on": "cart", "call": "Items" },
              { "id": "graph", "call": "Shop.Lib.Text.NewGraph", "save": "graph" },
              { "id": "grow", "on": "graph", "call": "Add", "args": [7] },
              { "id": "typo", "call": "Shop.Lib.Text.Slag", "args": ["x"] }
            ]
            """);
        repo.Commit("a library");

        var (exitCode, output) = await repo.Run("", "coverage");

        Assert.True(exitCode == 0, output);
        Assert.Matches(@"5 of \d+ public members of the library are called by a step\.", output);
        // A member of a generic type is counted once, under the type as it is declared; what no step can name is left out.
        Assert.DoesNotContain("Graph", output);
        Assert.Contains("  call    Shop.Lib.Text.Upper(string text) : string", output);
        Assert.Contains("  on      Shop.Lib.Cart: Add(string item) : void", output);
        Assert.DoesNotContain("  call    Shop.Lib.Text.Slug(", output);
        Assert.DoesNotContain("  new     Shop.Lib.Cart(", output);
        Assert.DoesNotContain("  on      Shop.Lib.Cart: Add(string item, int count)", output);
        // What the compiler wrote for a record, and properties of an object, are not the library's own code to reach.
        Assert.Contains("  Shop.Lib.Stamp (1 member)", output);
        Assert.DoesNotContain("Shop.Lib.Stamp:", output);
        Assert.DoesNotContain("Cart: Items", output);
        Assert.Contains("note: step typo called nothing:", output);
    }

    [Fact]
    public async Task Coverage_says_which_kinds_it_knows()
    {
        using var repo = new TargetRepo();
        repo.Write(".netanything/config.json", """{ "kind": "console", "start": { "command": "dotnet" } }""");
        repo.Write(".netanything/requests.json", """[ { "id": "run", "args": ["x"] } ]""");

        var (exitCode, output) = await repo.Run("", "coverage");

        Assert.Equal(1, exitCode);
        Assert.Contains("For a console app, 'net-anything probe' tells how much the recording checks.", output);
    }
}
