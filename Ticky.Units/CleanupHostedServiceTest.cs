using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using BaseConstants = Ticky.Base.Constants;
using Ticky.Internal.Services.Hosted;

namespace Ticky.Units;

/// <summary>Which uploaded files the cleanup job deletes. It works on the real uploads folder of the test run.</summary>
public class CleanupHostedServiceTest
{
    /// <summary>Lets a test run one pass of the job instead of waiting for its timer.</summary>
    private class RunnableCleanupHostedService(IServiceScopeFactory serviceScopeFactory)
        : CleanupHostedService(serviceScopeFactory)
    {
        public Task RunOnceAsync() => OnRun();
    }

    private TestDatabase _db = null!;
    private ServiceProvider _provider = null!;
    private readonly List<string> _paths = [];

    [SetUp]
    public async Task Setup()
    {
        _db = await TestDatabase.CreateAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => _db.CreateDbContext());
        _provider = services.BuildServiceProvider();

        Directory.CreateDirectory(BaseConstants.SAVE_UPLOADED_FILES_PATH);
        Directory.CreateDirectory(BaseConstants.SAVE_UPLOADED_IMAGES_PATH);
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var path in _paths)
            File.Delete(path);

        _paths.Clear();
        _provider.Dispose();
        _db.Dispose();
    }

    /// <summary>A file in the uploads folder, written this long ago.</summary>
    private string NewUpload(TimeSpan age) => NewFile(BaseConstants.SAVE_UPLOADED_FILES_PATH, age);

    /// <summary>A file in the images folder, written this long ago.</summary>
    private string NewImage(TimeSpan age) => NewFile(BaseConstants.SAVE_UPLOADED_IMAGES_PATH, age);

    private string NewFile(string folderPath, TimeSpan age)
    {
        var path = Path.Combine(folderPath, Path.GetRandomFileName());
        File.WriteAllText(path, "content");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
        _paths.Add(path);
        return path;
    }

    [Test]
    public async Task Job_DeletesOldFilesWithoutAnAttachment_KeepsRecentAndAttachedOnes()
    {
        var old = CleanupHostedService.UnlinkedAttachmentMinAge + TimeSpan.FromMinutes(5);
        var leftover = NewUpload(old);
        var attached = NewUpload(old);
        // Like a file of a comment being posted: written, but its attachment isn't saved yet.
        var beingPosted = NewUpload(TimeSpan.Zero);

        using (var db = _db.CreateDbContext())
        {
            db.Attachments.Add(new Attachment { CardId = _db.CardIds[0], FileName = Path.GetFileName(attached), OriginalName = "plan.pdf" });
            await db.SaveChangesAsync();
        }

        var job = new RunnableCleanupHostedService(_provider.GetRequiredService<IServiceScopeFactory>());

        try
        {
            await job.RunOnceAsync();
        }
        finally
        {
            job.Dispose();
        }

        Assert.That(File.Exists(leftover), Is.False);
        Assert.That(File.Exists(attached), Is.True);
        Assert.That(File.Exists(beingPosted), Is.True);
    }

    [Test]
    public async Task Job_WhileAnImportRuns_LeavesItsFiles()
    {
        var unrecorded = NewUpload(CleanupHostedService.UnlinkedAttachmentMinAge + TimeSpan.FromMinutes(5));
        var job = new RunnableCleanupHostedService(_provider.GetRequiredService<IServiceScopeFactory>());

        try
        {
            using (await ProjectTransferGate.EnterAsync())
                await job.RunOnceAsync();

            Assert.That(File.Exists(unrecorded), Is.True);

            await job.RunOnceAsync();

            Assert.That(File.Exists(unrecorded), Is.False, "nothing runs any more");

            using var pass = await ProjectTransferGate.EnterAsync(maxWait: TimeSpan.Zero);
            Assert.That(pass, Is.Not.Null, "imports can run again");
        }
        finally
        {
            job.Dispose();
        }
    }

    [Test]
    public async Task Job_DeletesOldUnusedImages_KeepsProfilePicturesProjectImagesAndRecentOnes()
    {
        var old = CleanupHostedService.UnlinkedAttachmentMinAge + TimeSpan.FromMinutes(5);
        var leftover = NewImage(old);
        var profilePicture = NewImage(old);
        var projectImage = NewImage(old);
        // Like a project image being uploaded: written, but the project isn't saved yet.
        var beingUploaded = NewImage(TimeSpan.Zero);

        using (var db = _db.CreateDbContext())
        {
            (await db.Users.SingleAsync(x => x.Id == _db.ProjectMemberId)).ProfilePictureFileName = Path.GetFileName(profilePicture);
            (await db.Projects.SingleAsync(x => x.Id == _db.ProjectId)).ImageFileName = Path.GetFileName(projectImage);
            await db.SaveChangesAsync();
        }

        var job = new RunnableCleanupHostedService(_provider.GetRequiredService<IServiceScopeFactory>());

        try
        {
            await job.RunOnceAsync();
        }
        finally
        {
            job.Dispose();
        }

        Assert.That(File.Exists(leftover), Is.False);
        Assert.That(File.Exists(profilePicture), Is.True);
        Assert.That(File.Exists(projectImage), Is.True);
        Assert.That(File.Exists(beingUploaded), Is.True);
    }
}
