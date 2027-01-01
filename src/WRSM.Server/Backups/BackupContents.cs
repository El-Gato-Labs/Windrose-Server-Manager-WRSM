namespace WRSM.Server.Backups;

// Where a backup folder keeps what a restore puts back. WRSM's own backups mirror the install (R5/Saved/SaveProfiles and
// R5/ServerDescription.json). Backups made by an external script hold one profile at the top of the folder, named like
// the profile it was copied from, with ServerDescription.json next to it.
internal sealed record BackupContents(string SaveProfiles, string ServerDescription, string? SingleProfile)
{
    // SaveProfiles is a folder whose children are profiles in both layouts. SingleProfile is set for the external layout:
    // such a backup says nothing about the other profiles of the install, so a restore must leave those alone.
    public static BackupContents Locate(string backupDirectory, BackupMetadata metadata, bool legacy)
    {
        var saveProfiles = Path.Combine(backupDirectory, Path.Combine(BackupLayout.SaveProfilesPath));
        if (legacy &&
            !Directory.Exists(saveProfiles) &&
            ReadProfileName(metadata.SourceProfile) is { } profile &&
            Directory.Exists(Path.Combine(backupDirectory, profile)))
        {
            return new BackupContents(
                backupDirectory,
                Path.Combine(backupDirectory, BackupLayout.ServerDescriptionPath[^1]),
                profile);
        }

        return new BackupContents(
            saveProfiles,
            Path.Combine(backupDirectory, Path.Combine(BackupLayout.ServerDescriptionPath)),
            null);
    }

    // The profile's folder name, and only when the recorded source really is a profile folder of an install
    // (.../R5/Saved/SaveProfiles/<profile>): the name becomes a folder in the live save data.
    public static string? ReadProfileName(string? sourceProfile)
    {
        if (string.IsNullOrWhiteSpace(sourceProfile))
        {
            return null;
        }

        var segments = sourceProfile.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
        var parent = BackupLayout.SaveProfilesPath;
        if (segments.Length <= parent.Length ||
            !segments[^(parent.Length + 1)..^1].SequenceEqual(parent, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        var profile = segments[^1];
        return BackupLayout.IsSafeSegment(profile) ? profile : null;
    }
}
