using BuildingBlocks.Security;
using Microsoft.AspNetCore.Authorization;

namespace Catalog.Api;

/// <summary>
/// Admin catalog authorization (F03 section 11). Reads need <c>catalog:read</c> OR <c>catalog:write</c> (write implies read, so
/// tokens issued before catalog:read existed keep working). Every non-GET admin endpoint additionally needs <c>catalog:write</c>.
/// </summary>
public static class CatalogPolicies
{
    public const string ReadPermission = "catalog:read";
    public const string WritePermission = "catalog:write";

    /// <summary>Named policy: the caller holds catalog:read or catalog:write.</summary>
    public const string AdminRead = "catalog.admin-read";

    public static string AdminWrite => Permissions.Policy(WritePermission);

    public static IServiceCollection AddCatalogAuthorization(this IServiceCollection services) =>
        services.AddAuthorization(o => o.AddPolicy(AdminRead, p => p
            .RequireAuthenticatedUser()
            .RequireClaim(Permissions.ClaimType, ReadPermission, WritePermission)));

    /// <summary>
    /// Group convention: every endpoint that is not a plain GET/HEAD requires catalog:write on top of the group's read policy
    /// (policies are ANDed). Default-deny, so a newly added mutation cannot accidentally be reachable with read-only access.
    /// </summary>
    public static TBuilder RequireWriteForMutations<TBuilder>(this TBuilder group) where TBuilder : IEndpointConventionBuilder
    {
        group.Add(b =>
        {
            var methods = b.Metadata.OfType<HttpMethodMetadata>().SelectMany(m => m.HttpMethods).ToArray();
            var readOnly = methods.Length > 0 && methods.All(m => HttpMethods.IsGet(m) || HttpMethods.IsHead(m));
            if (!readOnly) b.Metadata.Add(new AuthorizeAttribute(AdminWrite));
        });
        return group;
    }
}
