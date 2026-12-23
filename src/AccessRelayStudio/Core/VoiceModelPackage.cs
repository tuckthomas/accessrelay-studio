namespace AccessRelayStudio.Core;

/// <summary>A voice download that Marketplace lists beside the voice models, but that installs itself.
/// Marketplace shows its card, progress and errors, and runs one download at a time.</summary>
internal interface IVoiceModelPackage
{
    /// <summary>Lowercase letters, digits and hyphens. It must not match a model listing.</summary>
    string Id { get; }
    string Name { get; }
    /// <summary>What it's for in a few words, such as "Voice training".</summary>
    string Purpose { get; }
    string Summary { get; }
    string License { get; }
    /// <summary>The publisher's page, on HTTPS.</summary>
    string SourceUrl { get; }
    long Bytes { get; }
    long InstalledBytes { get; }
    bool Installed { get; }
    /// <summary>Whether it has files to delete. A stopped setup can keep files without being installed.</summary>
    bool CanRemove { get; }

    /// <summary>Called often, so it must be quick. Include free disk space in the answer.</summary>
    ModelFit Rate(PcHardware pc);

    /// <summary>Runs away from the interface thread. Error messages are shown as they are.</summary>
    /// <param name="progress">The stage ("model" while downloading, "setup" while unpacking), then bytes done and in total. A total of 0 shows no meter.</param>
    Task InstallAsync(Action<string, long, long> progress, CancellationToken cancellation);

    /// <summary>Deletes its files. Error messages are shown as they are.</summary>
    void Remove();
}
