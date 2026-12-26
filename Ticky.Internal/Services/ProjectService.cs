namespace Ticky.Internal.Services;

/// <summary>
/// Creating, renaming and deleting projects and setting their images, for both the web UI and the API. Anyone can create a project and becomes
/// its admin; only its admins may change or delete it. Members are managed by <see cref="MembershipService"/>.
/// </summary>
public class ProjectService(IDbContextFactory<DataContext> dbContextFactory)
{
    public async Task<OperationResult<Project>> CreateAsync(int userId, string name)
    {
        name = name?.Trim() ?? string.Empty;

        if (OperationResult.RequireText(name, nameof(Project.Name)) is { } empty)
            return empty;

        using var db = dbContextFactory.CreateDbContext();

        var project = new Project { Name = name };
        project.Memberships.Add(new ProjectMembership
        {
            ProjectId = 0,
            UserId = userId,
            IsAdmin = true,
            AddedAt = DateTime.Now,
        });

        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    public async Task<OperationResult<Project>> RenameAsync(int projectId, int userId, string name)
    {
        name = name?.Trim() ?? string.Empty;

        if (OperationResult.RequireText(name, nameof(Project.Name)) is { } empty)
            return empty;

        using var db = dbContextFactory.CreateDbContext();

        if (await db.CheckProjectAdminAsync(projectId, userId, "edit the project") is { } denied)
            return denied;

        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == projectId);

        if (project is null)
            return OperationResult.NotFound(BoardAccessHelper.PROJECT_NOT_FOUND);

        project.Name = name;

        await db.SaveChangesAsync();
        return project;
    }

    /// <summary>
    /// Gives the project an image, like a logo, shown in place of its initial. It replaces the one it had, which the
    /// cleanup job deletes. Only images <see cref="UploadedImageHelper.Check"/> takes are accepted.
    /// </summary>
    public async Task<OperationResult<Project>> SetImageAsync(int projectId, int userId, Stream content, string fileName, long length)
    {
        if (UploadedImageHelper.Check(fileName, length) is { } invalid)
            return invalid;

        using var db = dbContextFactory.CreateDbContext();

        // Checked before writing, so no file is stored for a project the user may not change.
        if (await db.CheckProjectAdminAsync(projectId, userId, "edit the project") is { } denied)
            return denied;

        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == projectId);

        if (project is null)
            return OperationResult.NotFound(BoardAccessHelper.PROJECT_NOT_FOUND);

        var stored = await UploadedImageHelper.WriteAsync(content, fileName);

        try
        {
            project.ImageFileName = stored;
            await db.SaveChangesAsync();
        }
        catch
        {
            UploadedImageHelper.Delete(stored);
            throw;
        }

        return project;
    }

    /// <summary>Takes the project's image away, so it shows its initial again.</summary>
    public async Task<OperationResult<Project>> RemoveImageAsync(int projectId, int userId)
    {
        using var db = dbContextFactory.CreateDbContext();

        if (await db.CheckProjectAdminAsync(projectId, userId, "edit the project") is { } denied)
            return denied;

        var project = await db.Projects.FirstOrDefaultAsync(x => x.Id == projectId);

        if (project is null)
            return OperationResult.NotFound(BoardAccessHelper.PROJECT_NOT_FOUND);

        project.ImageFileName = null;

        await db.SaveChangesAsync();
        return project;
    }

    /// <summary>Deletes the project with all its boards.</summary>
    public async Task<OperationResult> DeleteAsync(int projectId, int userId)
    {
        using var db = dbContextFactory.CreateDbContext();

        if (await db.CheckProjectAdminAsync(projectId, userId, "delete the project") is { } denied)
            return denied;

        await db.Projects.Where(x => x.Id == projectId).ExecuteDeleteAsync();
        return OperationResult.Success;
    }
}
