// Copied from Katalepsis Horizen.Ria.Tests/Features/RiaControllerRoleTests.cs at commit 9847e4f.
using System.Reflection;
using KatalepsisFT.Orbit.Features.Api;
using KatalepsisFT.Orbit.Host;
using KatalepsisFT.Orbit.Hosting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using KatalepsisFT.Web.Orbit;
using Shouldly;

namespace KatalepsisFT.Orbit.Tests.Features;

/// <summary>
/// Reflection checks over every controller in src/KatalepsisFT.Web/Orbit against the role rules of design §3.
/// The Web assembly is only inspected; no host is started.
/// </summary>
public class RiaControllerRoleTests
{
    // Changed from Katalepsis: the controllers live in KatalepsisFT.Web (namespace KatalepsisFT.Web.Orbit) under api/orbit.
    private const string Ns = "KatalepsisFT.Web.Orbit";
    private const string Base = "api/orbit";

    // Changed from Katalepsis: this system's Roles has no RolesCollection; the three roles Orbit checks are listed here.
    private static readonly string[] KnownRoles = [Roles.Admin, Roles.Trader, Roles.Analyst];
    private static readonly string[] Read = [Roles.Admin, Roles.Trader, Roles.Analyst];
    private static readonly string[] Write = [Roles.Admin, Roles.Trader];
    private static readonly string[] AdminOnly = [Roles.Admin];

    /// <summary>
    /// Expected role set per action (design §3). Every action must be listed, so a new endpoint fails this test until it is classified.
    /// </summary>
    private static readonly Dictionary<string, string[]> Expected = new()
    {
        // platform
        ["GET api/orbit/status"] = Read,
        ["GET api/orbit/audit"] = Read,
        ["POST api/orbit/demo/seed"] = AdminOnly,
        ["DELETE api/orbit/demo"] = AdminOnly,
        // firms: Admin writes
        ["GET api/orbit/firms"] = Read,
        ["GET api/orbit/firms/{id:int}"] = Read,
        ["POST api/orbit/firms"] = AdminOnly,
        ["PUT api/orbit/firms/{id:int}"] = AdminOnly,
        ["DELETE api/orbit/firms/{id:int}"] = AdminOnly,
        // accounts
        ["GET api/orbit/accounts"] = Read,
        ["GET api/orbit/accounts/{id:int}"] = Read,
        ["POST api/orbit/accounts"] = Write,
        ["PUT api/orbit/accounts/{id:int}"] = Write,
        ["DELETE api/orbit/accounts/{id:int}"] = AdminOnly,
        ["POST api/orbit/accounts/{id:int}/wallets"] = Write,
        ["DELETE api/orbit/accounts/{id:int}/wallets/{linkId:int}"] = Write,
        ["POST api/orbit/accounts/{id:int}/subscription"] = Write,
        ["POST api/orbit/accounts/{id:int}/mode"] = Write,
        ["POST api/orbit/accounts/{id:int}/mode/approve"] = AdminOnly, // the Live switch needs an Admin
        ["POST api/orbit/accounts/{id:int}/valuation"] = Write,
        ["POST api/orbit/accounts/{id:int}/halt"] = Write,
        ["POST api/orbit/accounts/{id:int}/resume"] = Write,
        ["POST api/orbit/accounts/{id:int}/proposals"] = Write,
        // wallets. Design §3 lists this GET without a role, i.e. Read; the controller is stricter (Admin, Trader) because it exposes the
        // inventory of the existing wallets. Kept as the documented current behaviour.
        ["GET api/orbit/wallets/available"] = Write,
        // models: Admin writes and approvals
        ["GET api/orbit/models"] = Read,
        ["GET api/orbit/models/{id:int}"] = Read,
        ["POST api/orbit/models"] = AdminOnly,
        ["POST api/orbit/models/{id:int}/versions"] = AdminOnly,
        ["POST api/orbit/models/{id:int}/versions/{versionId:int}/submit"] = AdminOnly,
        ["POST api/orbit/models/{id:int}/versions/{versionId:int}/approve"] = AdminOnly,
        ["POST api/orbit/models/{id:int}/versions/{versionId:int}/reject"] = AdminOnly,
        ["GET api/orbit/models/{id:int}/preview"] = Read,
        ["POST api/orbit/models/{id:int}/backtests"] = Write, // queueing a run does not change the model
        ["GET api/orbit/models/{id:int}/backtests"] = Read,
        ["POST api/orbit/models/catalogue/sync"] = AdminOnly,
        // backtests
        ["GET api/orbit/backtests/{id:int}"] = Read,
        // proposals: Admin or Trader approve
        ["GET api/orbit/proposals"] = Read,
        ["GET api/orbit/proposals/{id:int}"] = Read,
        ["POST api/orbit/proposals/{id:int}/approve"] = Write,
        ["POST api/orbit/proposals/{id:int}/reject"] = Write,
        ["POST api/orbit/proposals/{id:int}/cancel"] = Write,
        ["PUT api/orbit/proposals/{id:int}/orders/{orderId:int}/execution"] = Write,
        ["PUT api/orbit/proposals/{id:int}/execution"] = Write,
        // execution
        ["GET api/orbit/execution/status"] = Read,
        // direct indexing and tax (written for Orbit)
        ["GET api/orbit/accounts/{id:int}/direct-index"] = Read,
        ["POST api/orbit/accounts/{id:int}/direct-index/preview"] = Read, // a what-if: computes, stores nothing
        ["PUT api/orbit/accounts/{id:int}/direct-index"] = Write,
        ["GET api/orbit/accounts/{id:int}/tax"] = Read,
        ["GET api/orbit/tax/summary"] = Read,
        ["PUT api/orbit/accounts/{id:int}/tax/settings"] = Write,
        ["POST api/orbit/accounts/{id:int}/tax/harvest"] = Write,
        ["GET api/orbit/proposals/{id:int}/harvest"] = Read,
        ["GET api/orbit/accounts/{id:int}/statement"] = Read,
        ["GET api/orbit/fees/summary"] = Read,
        ["GET api/orbit/people"] = Read,
        ["POST api/orbit/execution/halt"] = Write,
        ["POST api/orbit/execution/halts/{haltId:int}/release"] = AdminOnly,
    };

    private sealed record ActionInfo(Type Controller, MethodInfo Method, string Verb, string Route, string[] Roles)
    {
        public string Key => $"{Verb} {Route}";

        public override string ToString() => $"{Controller.Name}.{Method.Name} ({Key})";
    }

    private static readonly Assembly WebAssembly = typeof(RiaFirmsController).Assembly;

    private static IReadOnlyList<Type> Controllers { get; } = WebAssembly
        .GetTypes()
        .Where(t => t.Namespace == Ns && !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t))
        .OrderBy(t => t.Name, StringComparer.Ordinal)
        .ToList();

    private static IReadOnlyList<ActionInfo> Actions { get; } = Controllers.SelectMany(Describe).ToList();

    private static IEnumerable<ActionInfo> Describe(Type controller)
    {
        string prefix = controller.GetCustomAttribute<RouteAttribute>()?.Template ?? string.Empty;
        foreach (MethodInfo method in PublicActionMethods(controller))
        {
            foreach (HttpMethodAttribute http in method.GetCustomAttributes<HttpMethodAttribute>())
            {
                string route = string.IsNullOrEmpty(http.Template) ? prefix : $"{prefix}/{http.Template}";
                string[] roles = RolesOf(method);
                foreach (string verb in http.HttpMethods)
                {
                    yield return new ActionInfo(controller, method, verb, route, roles);
                }
            }
        }
    }

    private static IEnumerable<MethodInfo> PublicActionMethods(Type controller) =>
        controller
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttribute<NonActionAttribute>() is null);

    private static string[] RolesOf(MethodInfo method) =>
        method
            .GetCustomAttributes<AuthorizeAttribute>()
            .SelectMany(a => (a.Roles ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct()
            .OrderBy(r => r, StringComparer.Ordinal)
            .ToArray();

    private static string[] Sorted(IEnumerable<string> roles) => roles.OrderBy(r => r, StringComparer.Ordinal).ToArray();

    private static bool IsWrite(string verb) => verb is "POST" or "PUT" or "DELETE" or "PATCH";

    // ---------------------------------------------------------------- structure

    [Fact]
    public void The_Ria_controller_folder_is_found_and_not_empty()
    {
        Controllers.Select(c => c.Name)
            .ShouldBe(
                [
                    nameof(OrbitDirectIndexController),
                    nameof(OrbitPeopleController),
                    nameof(OrbitStatementController),
                    nameof(OrbitTaxController),
                    nameof(RiaAccountsController),
                    nameof(RiaBacktestsController),
                    nameof(RiaExecutionController),
                    nameof(RiaFirmsController),
                    nameof(RiaModelsController),
                    nameof(RiaPlatformController),
                    nameof(RiaProposalsController),
                    nameof(RiaWalletsController),
                ]
            );
    }

    [Fact]
    public void Every_controller_derives_from_RiaControllerBase()
    {
        List<string> offenders = Controllers.Where(c => !typeof(RiaControllerBase).IsAssignableFrom(c)).Select(c => c.FullName!).ToList();

        offenders.ShouldBeEmpty();
    }

    [Fact]
    public void No_type_in_the_Ria_namespace_is_a_controller_outside_RiaControllerBase()
    {
        WebAssembly
            .GetTypes()
            .Where(t => t.Namespace == Ns && typeof(ControllerBase).IsAssignableFrom(t) && !typeof(RiaControllerBase).IsAssignableFrom(t))
            .ShouldBeEmpty();
    }

    [Fact]
    public void The_base_class_requires_authentication_and_the_module_switch()
    {
        typeof(RiaControllerBase).GetCustomAttribute<RiaEnabledAttribute>().ShouldNotBeNull("endpoints answer 404 while the module is off");
        typeof(RiaControllerBase).GetCustomAttribute<AuthorizeAttribute>().ShouldNotBeNull();
        typeof(RiaControllerBase).GetCustomAttribute<ApiControllerAttribute>().ShouldNotBeNull();
    }

    [Fact]
    public void Every_controller_has_a_route_under_api_v1_ria_and_nothing_allows_anonymous_access()
    {
        foreach (Type controller in Controllers)
        {
            string template = controller.GetCustomAttribute<RouteAttribute>().ShouldNotBeNull($"{controller.Name} needs a [Route]").Template;
            template.ShouldStartWith(Base);
            controller.GetCustomAttribute<AllowAnonymousAttribute>().ShouldBeNull(controller.Name);
            foreach (MethodInfo method in PublicActionMethods(controller))
            {
                method.GetCustomAttribute<AllowAnonymousAttribute>().ShouldBeNull($"{controller.Name}.{method.Name}");
            }
        }
    }

    [Fact]
    public void Every_public_method_is_an_explicit_HTTP_action()
    {
        List<string> offenders = Controllers
            .SelectMany(c => PublicActionMethods(c).Where(m => !m.GetCustomAttributes<HttpMethodAttribute>().Any()).Select(m => $"{c.Name}.{m.Name}"))
            .ToList();

        offenders.ShouldBeEmpty("a public method without an HTTP verb attribute would answer every verb");
    }

    // ---------------------------------------------------------------- roles

    [Fact]
    public void Every_action_declares_its_roles_with_a_known_role_name()
    {
        Actions.ShouldNotBeEmpty();
        foreach (ActionInfo action in Actions)
        {
            action.Roles.ShouldNotBeEmpty($"{action} has no [Authorize(Roles = ...)], so any signed-in user could call it");
            action.Roles.ShouldAllBe(r => KnownRoles.Contains(r), action.ToString());
        }
    }

    [Fact]
    public void Every_action_also_pins_the_authentication_scheme_of_the_existing_api()
    {
        foreach (ActionInfo action in Actions)
        {
            action.Method.GetCustomAttributes<AuthorizeAttribute>().ShouldAllBe(a => a.AuthenticationSchemes == RiaAuth.Scheme, action.ToString());
        }
    }

    [Fact]
    public void The_action_list_matches_the_design_contract_exactly()
    {
        Actions.Select(a => a.Key).OrderBy(k => k, StringComparer.Ordinal).ShouldBe(Expected.Keys.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public void Every_action_allows_exactly_the_roles_of_the_design()
    {
        foreach (ActionInfo action in Actions)
        {
            action.Roles.ShouldBe(Sorted(Expected[action.Key]), action.ToString());
        }
    }

    [Fact]
    public void Writes_never_allow_the_Analyst()
    {
        // The direct-index preview is a POST only because it carries a body; it stores nothing.
        List<ActionInfo> writes = Actions.Where(a => IsWrite(a.Verb) && !a.Key.EndsWith("/direct-index/preview", StringComparison.Ordinal)).ToList();

        writes.ShouldNotBeEmpty();
        writes.Where(a => a.Roles.Contains(Roles.Analyst)).Select(a => a.ToString()).ShouldBeEmpty();
        writes.Where(a => !a.Roles.All(r => r is Roles.Admin or Roles.Trader)).ShouldBeEmpty();
    }

    [Fact]
    public void Reads_are_open_to_every_role_except_where_documented()
    {
        string[] stricter = ["GET api/orbit/wallets/available"];

        foreach (ActionInfo read in Actions.Where(a => a.Verb == "GET" && !stricter.Contains(a.Key)))
        {
            read.Roles.ShouldBe(Sorted(Read), read.ToString());
        }
    }

    [Fact]
    public void Wallet_inventory_is_limited_to_the_roles_that_link_wallets()
    {
        // Documented exception in design.md §3: the list exposes existing wallet names and only feeds the SMA wizard (a write flow).
        Actions.Single(a => a.Key == "GET api/orbit/wallets/available").Roles.ShouldBe(Sorted(Write));
    }

    [Fact]
    public void Firm_writes_are_admin_only()
    {
        List<ActionInfo> firmWrites = Actions.Where(a => a.Controller == typeof(RiaFirmsController) && IsWrite(a.Verb)).ToList();

        firmWrites.Count.ShouldBe(3);
        firmWrites.ShouldAllBe(a => a.Roles.SequenceEqual(AdminOnly), "firms POST, PUT and DELETE");
    }

    [Fact]
    public void Model_definition_writes_and_model_version_approvals_are_admin_only()
    {
        List<ActionInfo> modelWrites = Actions
            .Where(a => a.Controller == typeof(RiaModelsController) && IsWrite(a.Verb) && !a.Route.EndsWith("/backtests", StringComparison.Ordinal))
            .ToList();

        modelWrites.Select(a => a.Method.Name).OrderBy(n => n, StringComparer.Ordinal).ShouldBe(["Approve", "CreateModel", "CreateVersion", "Reject", "Submit", "SyncCatalogue"]);
        modelWrites.ShouldAllBe(a => a.Roles.SequenceEqual(AdminOnly));
    }

    [Fact]
    public void The_live_switch_approval_and_demo_and_release_endpoints_are_admin_only()
    {
        string[] adminOnly =
        [
            "POST api/orbit/accounts/{id:int}/mode/approve",
            "DELETE api/orbit/accounts/{id:int}",
            "DELETE api/orbit/firms/{id:int}",
            "POST api/orbit/demo/seed",
            "DELETE api/orbit/demo",
            "POST api/orbit/execution/halts/{haltId:int}/release",
        ];

        foreach (string key in adminOnly)
        {
            Actions.Single(a => a.Key == key).Roles.ShouldBe(AdminOnly, key);
        }
    }

    [Fact]
    public void Proposal_approval_is_open_to_admins_and_traders_but_not_analysts()
    {
        foreach (ActionInfo action in Actions.Where(a => a.Controller == typeof(RiaProposalsController) && IsWrite(a.Verb)))
        {
            action.Roles.ShouldBe(Sorted(Write), action.ToString());
        }
    }
}
