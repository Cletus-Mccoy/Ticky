namespace Ticky.Internal.Helpers;

/// <summary>
/// Images people upload to be shown, like profile pictures and project images. They're served publicly as static
/// files, so only the image types in <see cref="Constants.Avatars.CONTENT_TYPES"/> are taken, under a new random name.
/// Images nothing refers to anymore are deleted by the cleanup job.
/// </summary>
public static class UploadedImageHelper
{
    public const string WRONG_TYPE = "The file must be a PNG, JPG, GIF, WebP or AVIF image.";

    /// <summary>Why an image with this name and size would be refused, or null if it can be uploaded.</summary>
    /// <remarks>
    /// The extension decides how the file is served, so it's what is checked; a content type sent along can be faked.
    /// </remarks>
    public static OperationResult? Check(string name, long length)
    {
        if (!Constants.Avatars.CONTENT_TYPES.ContainsKey(UploadHelper.GetSafeExtension(name ?? string.Empty)))
            return OperationResult.Invalid("File", WRONG_TYPE);

        if (length > Constants.Limits.MAX_IMAGE_SIZE)
            return OperationResult.Invalid("File", $"The image is larger than {Constants.Limits.MAX_IMAGE_SIZE.ToHumanReadableSize()}.");

        return null;
    }

    /// <summary>
    /// Writes the image to a new file in the images folder and returns its name. At most
    /// <see cref="Constants.Limits.MAX_IMAGE_SIZE"/> is read; a longer stream, or one that fails, leaves no file behind.
    /// Check the image with <see cref="Check"/> first.
    /// </summary>
    public static async Task<string> WriteAsync(Stream content, string originalName)
    {
        var folderPath = Constants.SAVE_UPLOADED_IMAGES_PATH;
        Directory.CreateDirectory(folderPath);

        var fileName = UploadHelper.CreateStoredFileName(folderPath, originalName);
        var path = Path.Combine(folderPath, fileName);

        try
        {
            await using var file = new FileStream(path, FileMode.CreateNew);
            await new VerifiedStream(content, Constants.Limits.MAX_IMAGE_SIZE).CopyToAsync(file);
        }
        catch
        {
            Delete(fileName);
            throw;
        }

        return fileName;
    }

    /// <summary>Where the image is stored, whether or not it still exists; null for a name that isn't a plain file name.</summary>
    public static string? PathOf(string? fileName) =>
        string.IsNullOrEmpty(fileName) || Path.GetFileName(fileName) != fileName
            ? null
            : Path.GetFullPath(Path.Combine(Constants.SAVE_UPLOADED_IMAGES_PATH, fileName));

    /// <summary>Deletes an image no longer used, e.g. one written for a change that was refused.</summary>
    public static void Delete(string? fileName)
    {
        if (PathOf(fileName) is { } path && File.Exists(path))
            File.Delete(path);
    }
}
