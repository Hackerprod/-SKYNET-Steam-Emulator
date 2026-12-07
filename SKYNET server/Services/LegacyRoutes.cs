namespace SKYNET_server.Services;

// Web addresses of pages that no longer exist; they redirect for good so old links and bookmarks keep working.
public static class LegacyRoutes
{
    // Friends are users: the old Friends page is the friends filter of Users.
    public static IEndpointRouteBuilder MapLegacyRoutes(this IEndpointRouteBuilder app)
    {
        app.MapGet("/friends", () => Results.Redirect("/users?filter=friends", permanent: true));
        return app;
    }
}
