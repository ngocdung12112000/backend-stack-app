using System.Net;

namespace Catalog.IntegrationTests;

/// <summary>F03 section 11: admin reads need catalog:read or catalog:write, every admin mutation needs catalog:write.</summary>
[Collection(CatalogCollection.Name)]
public class AdminPermissionTests(CatalogFactory factory)
{
    private static readonly Guid AnyId = Guid.NewGuid();

    public static TheoryData<string> ReadPaths => new()
    {
        "/api/v1/admin/products",
        $"/api/v1/admin/products/{AnyId}",
        "/api/v1/admin/categories",
        $"/api/v1/admin/categories/{AnyId}",
        "/api/v1/admin/brands",
        $"/api/v1/admin/brands/{AnyId}",
    };

    public static TheoryData<string, string> MutationRoutes => new()
    {
        { "POST", "/api/v1/admin/products" },
        { "PUT", $"/api/v1/admin/products/{AnyId}" },
        { "PUT", $"/api/v1/admin/products/{AnyId}/options" },
        { "PUT", $"/api/v1/admin/products/{AnyId}/variants/SKU-1" },
        { "DELETE", $"/api/v1/admin/products/{AnyId}/variants/SKU-1" },
        { "PUT", $"/api/v1/admin/products/{AnyId}/images" },
        { "POST", $"/api/v1/admin/products/{AnyId}/publish" },
        { "POST", $"/api/v1/admin/products/{AnyId}/unpublish" },
        { "POST", $"/api/v1/admin/products/{AnyId}/archive" },
        { "POST", "/api/v1/admin/categories" },
        { "PUT", $"/api/v1/admin/categories/{AnyId}" },
        { "DELETE", $"/api/v1/admin/categories/{AnyId}" },
        { "POST", "/api/v1/admin/brands" },
        { "PUT", $"/api/v1/admin/brands/{AnyId}" },
        { "DELETE", $"/api/v1/admin/brands/{AnyId}" },
    };

    [Theory]
    [MemberData(nameof(ReadPaths))]
    public async Task F03_Perm_ReadOnlyUser_CanReadAdminEndpoints(string path)
    {
        var response = await factory.With("catalog:read").Get(path);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden).And.NotBe(HttpStatusCode.Unauthorized);
        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound); // 404 only for the random id
    }

    [Fact]
    public async Task F03_Perm_ReadOnlyUser_ListsAdminProducts_Returns200()
    {
        (await factory.With("catalog:read").Get("/api/v1/admin/products")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.With("catalog:read").Get("/api/v1/admin/categories")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await factory.With("catalog:read").Get("/api/v1/admin/brands")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [MemberData(nameof(MutationRoutes))]
    public async Task F03_Perm_ReadOnlyUser_CannotMutate_Returns403(string method, string path)
    {
        var response = await factory.With("catalog:read").Send(new HttpMethod(method), path, new { name = "x" }, "\"1\"");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [MemberData(nameof(MutationRoutes))]
    public async Task F03_Perm_WriteUser_PassesAuthorizationOnMutations(string method, string path)
    {
        var response = await factory.With("catalog:write").Send(new HttpMethod(method), path, new { name = "x" }, "\"1\"");

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden).And.NotBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [MemberData(nameof(ReadPaths))]
    public async Task F03_Perm_WriteOnlyUser_StillReads_WriteImpliesRead(string path)
    {
        var response = await factory.With("catalog:write").Get(path);

        response.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task F03_Perm_ReadOnlyUser_CannotCreateProduct_ButWriteUserCan()
    {
        var body = new { name = CatalogClient.Unique("Perm"), description = "d", categoryIds = Array.Empty<Guid>() };

        (await factory.With("catalog:read").Send(HttpMethod.Post, "/api/v1/admin/products", body)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await factory.With("catalog:write", "catalog:read").Send(HttpMethod.Post, "/api/v1/admin/products", body)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("orders:read")]
    [InlineData("users:read")]
    public async Task F03_Perm_UnrelatedPermission_IsForbiddenEverywhere(string permission)
    {
        var client = factory.With(permission);

        (await client.Get("/api/v1/admin/products")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.Send(HttpMethod.Post, "/api/v1/admin/brands", new { name = "x" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task F03_Perm_Anonymous_IsUnauthorized_AndPublicReadsStayOpen()
    {
        var anon = factory.Anonymous();

        (await anon.Get("/api/v1/admin/products")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.Send(HttpMethod.Post, "/api/v1/admin/brands", new { name = "x" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await anon.Get("/api/v1/products")).StatusCode.Should().Be(HttpStatusCode.OK);
    }
}
