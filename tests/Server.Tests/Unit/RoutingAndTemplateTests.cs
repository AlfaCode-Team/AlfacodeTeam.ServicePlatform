using Hkm.Plugin.HttpRouting;
using Hkm.Plugin.HttpRouting.Api.Contracts;
using Hkm.Plugin.Templates;
using Hkm.Plugin.Templates.Api.Contracts;
using KernelTests.Harness;

namespace ServerTests.Unit;

/// <summary>Route matching, URL generation, and the template language.</summary>
public static class RoutingAndTemplateTests
{
    private const string RoutingArea = "Routing: matching and URL generation";
    private const string TemplateArea = "Templates: parsing, escaping and layouts";

    private static System.Threading.Tasks.Task Nothing(Hkm.Plugin.Http.Api.Contracts.IHttpContext _) =>
        System.Threading.Tasks.Task.CompletedTask;

    public static void Register(TestRegistry r)
    {
        // ── Routing ──────────────────────────────────────────────────────────

        // REGRESSION. Static initialisers run in DECLARATION order, and `None` was
        // declared before `EmptyParameters` — so its initialiser read that property
        // before it had been assigned, and RouteMatch.None.Parameters was null at
        // runtime despite the initialiser visibly setting it. Any caller reading the
        // parameters of a no-match got a NullReferenceException.
        //
        // The middleware happens not to read them on a miss, which is why nothing
        // failed; it was a landmine in a public API, and the compiler's CS8601 was
        // right about it.
        r.Add(RoutingArea, "RouteMatch.None has non-null collections", () =>
        {
            Assert.NotNull(RouteMatch.None.Parameters);
            Assert.NotNull(RouteMatch.None.AllowedMethods);
            Assert.Equal(0, RouteMatch.None.Parameters.Count);
        });

        r.Add(RoutingArea, "a missed match carries usable empty collections", () =>
        {
            var match = new RouteBuilder().Get("/only", Nothing).Build().Match("GET", "/other");

            Assert.False(match.Found);
            Assert.NotNull(match.Parameters);
            Assert.Equal(0, match.Parameters.Count);
        });

        r.Add(RoutingArea, "a static route beats a dynamic one that also matches", () =>
        {
            // ORDER MUST NOT MATTER. The dynamic route is declared FIRST here on
            // purpose: if matching walked the declarations in order, /users/me would
            // be swallowed by /users/{id} and the literal route would be unreachable.
            var table = new RouteBuilder()
                .Get("/users/{id:num}", Nothing, name: "user.show")
                .Get("/users/me", Nothing, name: "user.me")
                .Build();

            Assert.Equal<string?>("user.me", table.Match("GET", "/users/me").Route?.Name);
            Assert.Equal<string?>("user.show", table.Match("GET", "/users/7").Route?.Name);
        });

        r.Add(RoutingArea, "a typed parameter refuses a value of the wrong shape", () =>
        {
            var table = new RouteBuilder().Get("/users/{id:num}", Nothing).Build();

            Assert.True(table.Match("GET", "/users/7").Found);
            Assert.False(table.Match("GET", "/users/seven").Found,
                "{id:num} must not match letters");
        });

        r.Add(RoutingArea, "captured parameters are returned", () =>
        {
            var table = new RouteBuilder().Get("/posts/{year:num}/{slug:slug}", Nothing).Build();

            var match = table.Match("GET", "/posts/2026/one-plugin-one-thing");

            Assert.True(match.Found);
            Assert.Equal<string?>("2026", match.Parameters["year"]);
            Assert.Equal<string?>("one-plugin-one-thing", match.Parameters["slug"]);
        });

        r.Add(RoutingArea, "{x:path} crosses slashes but refuses a traversal", () =>
        {
            var table = new RouteBuilder().Get("/files/{rest:path}", Nothing).Build();

            Assert.True(table.Match("GET", "/files/a/b/c.txt").Found);
            Assert.False(table.Match("GET", "/files/a/../../etc/passwd").Found,
                "{x:path} is the type for filesystem paths and must refuse a dot segment");
        });

        r.Add(RoutingArea, "a more specific pattern wins over a catch-all", () =>
        {
            var table = new RouteBuilder()
                .Get("/files/{rest:path}", Nothing, name: "files.any")
                .Get("/files/{a}/{b}", Nothing, name: "files.two")
                .Build();

            Assert.Equal<string?>("files.two", table.Match("GET", "/files/x/y").Route?.Name);
            Assert.Equal<string?>("files.any", table.Match("GET", "/files/x/y/z").Route?.Name);
        });

        r.Add(RoutingArea, "an enum parameter accepts only its members", () =>
        {
            var table = new RouteBuilder().Get("/posts/{state:enum(draft|published)}", Nothing).Build();

            Assert.True(table.Match("GET", "/posts/draft").Found);
            Assert.True(table.Match("GET", "/posts/published").Found);
            Assert.False(table.Match("GET", "/posts/deleted").Found);
        });

        r.Add(RoutingArea, "HEAD falls back to the GET route", () =>
        {
            // Without it every page 404s for a link checker and an uptime monitor,
            // which is most HEAD traffic.
            var table = new RouteBuilder().Get("/page", Nothing).Build();

            Assert.True(table.Match("HEAD", "/page").Found);
        });

        r.Add(RoutingArea, "a host group scopes a route, and an ungrouped route is global", () =>
        {
            var builder = new RouteBuilder();
            builder.Group(group => group.Get("/", Nothing, name: "brand.home"), host: "brand.test");
            builder.Get("/shared", Nothing, name: "shared");
            var table = builder.Build();

            Assert.Equal<string?>("brand.home", table.Match("GET", "/", "brand.test").Route?.Name);
            Assert.False(table.Match("GET", "/", "other.test").Found,
                "a host-scoped route must not answer on another host");
            Assert.True(table.Match("GET", "/shared", "other.test").Found,
                "an ungrouped route is reachable from every host");
        });

        r.Add(RoutingArea, "the port is not part of the host for matching", () =>
        {
            // A site on :8080 in development and :443 in production is the same site.
            var builder = new RouteBuilder();
            builder.Group(group => group.Get("/", Nothing, name: "brand.home"), host: "brand.test");

            Assert.True(builder.Build().Match("GET", "/", "brand.test:8080").Found);
        });

        r.Add(RoutingArea, "url() builds a path and validates each value", () =>
        {
            var table = new RouteBuilder().Get("/users/{id:num}", Nothing, name: "user.show").Build();

            Assert.Equal<string?>("/users/7", table.Url("user.show", new Dictionary<string, string> { ["id"] = "7" }));

            // THROWN AT THE CALL SITE, rather than returning a URL the matcher
            // provably cannot match. A link that 404s is found by a user in
            // production; an exception is found by whoever wrote the call.
            Assert.Throws<ArgumentException>(() =>
                table.Url("user.show", new Dictionary<string, string> { ["id"] = "abc" }));
        });

        r.Add(RoutingArea, "two routes claiming one name fail at build, naming both", () =>
        {
            var builder = new RouteBuilder()
                .Get("/a", Nothing, name: "same")
                .Get("/b", Nothing, name: "same");

            var failure = Assert.Throws<ArgumentException>(() => builder.Build());
            Assert.Contains(failure.Message, "/a");
            Assert.Contains(failure.Message, "/b");
        });

        r.Add(RoutingArea, "a pattern that could never match fails at build", () =>
        {
            Assert.Throws<ArgumentException>(() => new RouteBuilder().Get("no-slash", Nothing).Build());
            Assert.Throws<ArgumentException>(() => new RouteBuilder().Get("/{a}/{a}", Nothing).Build());
            Assert.Throws<ArgumentException>(() => new RouteBuilder().Get("/{a:nonsense}", Nothing).Build());
            Assert.Throws<ArgumentException>(() => new RouteBuilder().Get("/{rest:path}/after", Nothing).Build());
        });

        r.Add(RoutingArea, "a group's filters merge and a route's own alias replaces one", () =>
        {
            var builder = new RouteBuilder();
            builder.Group(
                group => group.Get("/x", Nothing, name: "x", filters: ["throttle:5,1"]),
                filters: ["auth", "throttle:60,1"]);

            var route = builder.Build().Match("GET", "/x").Route!;

            Assert.SequenceEqual(new[] { "auth", "throttle:5,1" }, route.Filters,
                "a route's own throttle must REPLACE the group's, not run the stage twice");
        });

        // ── Templates ────────────────────────────────────────────────────────

        r.AddAsync(TemplateArea, "interpolation escapes by default", async () =>
        {
            var renderer = Renderer(("x", "Hello {{ value }}"));

            var html = await renderer.RenderAsync("x", new Dictionary<string, object?>
            {
                ["value"] = "<script>alert('x')&</script>",
            });

            Assert.Contains(html, "&lt;script&gt;");
            Assert.Contains(html, "&amp;");
            Assert.Contains(html, "&#39;");
            Assert.False(html.Contains("<script>", StringComparison.Ordinal),
                "{{ }} must escape — it is the only reason this language is safe near user data");
        });

        r.AddAsync(TemplateArea, "{{{ }}} does not escape", async () =>
        {
            var renderer = Renderer(("x", "{{{ value }}}"));

            var html = await renderer.RenderAsync("x", new Dictionary<string, object?>
            {
                ["value"] = "<b>bold</b>",
            });

            Assert.Equal<string?>("<b>bold</b>", html);
        });

        // REGRESSION. ParseBlock left `position` at the end of the LAST TAG, so Parse's
        // end-of-input check read any trailing markup as a stray closing tag — and
        // every template with text after its final tag failed to parse. Which is most.
        r.AddAsync(TemplateArea, "trailing text after the last tag parses", async () =>
        {
            var renderer = Renderer(("x", "before {{ v }} after, and more text\n"));

            var html = await renderer.RenderAsync("x", new Dictionary<string, object?> { ["v"] = "X" });

            Assert.Equal<string?>("before X after, and more text\n", html);
        });

        r.AddAsync(TemplateArea, "#each iterates, and #if/else branches", async () =>
        {
            var renderer = Renderer(("x",
                "{{#if items}}{{#each items}}[{{ . }}@{{ @index }}]{{/each}}{{else}}empty{{/if}}"));

            var filled = await renderer.RenderAsync("x", new Dictionary<string, object?>
            {
                ["items"] = new[] { "a", "b" },
            });

            Assert.Equal<string?>("[a@0][b@1]", filled);

            var empty = await renderer.RenderAsync("x", new Dictionary<string, object?>
            {
                ["items"] = Array.Empty<string>(),
            });

            Assert.Equal<string?>("empty", empty);
        });

        r.AddAsync(TemplateArea, "a layout wraps the page at its slot", async () =>
        {
            var renderer = Renderer(
                ("shell", "<html>{{$ body}}</html>"),
                ("page", "{{< shell}}<p>{{ v }}</p>"));

            var html = await renderer.RenderAsync("page", new Dictionary<string, object?> { ["v"] = "hi" });

            Assert.Equal<string?>("<html><p>hi</p></html>", html);
        });

        r.AddAsync(TemplateArea, "a dotted name walks into the model", async () =>
        {
            var renderer = Renderer(("x", "{{ user.name }}"));

            var html = await renderer.RenderAsync("x", new Dictionary<string, object?>
            {
                ["user"] = new Dictionary<string, object?> { ["name"] = "Amina" },
            });

            Assert.Equal<string?>("Amina", html);
        });

        r.AddAsync(TemplateArea, "an absent name renders empty rather than throwing", async () =>
        {
            // A missing key is a page with a blank in it, not a 500. A template that
            // crashed on an absent optional field would make every nullable model
            // field a conditional.
            var renderer = Renderer(("x", "[{{ nope }}]"));

            Assert.Equal<string?>("[]", await renderer.RenderAsync("x"));
        });

        r.Add(TemplateArea, "an unclosed block is a parse error naming the template", () =>
        {
            var directory = Scratch(("x", "{{#if a}}no end"));
            var options = new TemplateOptions { Cache = false };
            options.SearchPaths.Add(directory);

            var renderer = new TemplateRenderer(options);

            var failure = Assert.Throws<TemplateSyntaxException>(() =>
                renderer.RenderAsync("x").GetAwaiter().GetResult());

            Assert.Contains(failure.Message, "x");
        });

        r.Add(TemplateArea, "a template name cannot escape the search paths", () =>
        {
            // A handler rendering "pages/" + slug is the normal way to build a CMS, so
            // a request can reach this. Without the check, ?page=../../appsettings
            // prints a file the application never meant to publish.
            var directory = Scratch(("x", "ok"));
            var options = new TemplateOptions { Cache = false };
            options.SearchPaths.Add(directory);

            var renderer = new TemplateRenderer(options);

            Assert.False(renderer.Exists("../../../etc/passwd"));
            Assert.False(renderer.Exists("/etc/passwd"));
            Assert.True(renderer.Exists("x"));
        });
    }

    private static ITemplateRenderer Renderer(params (string Name, string Source)[] templates)
    {
        var options = new TemplateOptions { Cache = false };
        options.SearchPaths.Add(Scratch(templates));
        return new TemplateRenderer(options);
    }

    private static string Scratch(params (string Name, string Source)[] templates)
    {
        var directory = Path.Combine(Path.GetTempPath(), "hkm-templates-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(directory);

        foreach (var (name, source) in templates)
        {
            File.WriteAllText(Path.Combine(directory, name + ".html"), source);
        }

        return directory;
    }
}
