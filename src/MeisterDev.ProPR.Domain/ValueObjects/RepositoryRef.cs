// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Domain.ValueObjects;

/// <summary>Stable provider-neutral repository identity.</summary>
public sealed record RepositoryRef
{
    /// <summary>Initializes a new instance of the <see cref="RepositoryRef" /> class.</summary>
    /// <param name="host">The provider host reference.</param>
    /// <param name="externalRepositoryId">The external repository identifier (stable GUID or provider key).</param>
    /// <param name="ownerOrNamespace">The owner or namespace.</param>
    /// <param name="projectPath">The project path.</param>
    /// <param name="repositoryName">
    ///     Human-readable repository name used for git remote URLs. Falls back to
    ///     <paramref name="externalRepositoryId" /> when not supplied.
    /// </param>
    /// <param name="projectDisplayName">Optional human-readable project name from discovery.</param>
    public RepositoryRef(
        ProviderHostRef host, string externalRepositoryId, string ownerOrNamespace, string projectPath, string? repositoryName = null,
        string? projectDisplayName = null)
    {
        this.Host = host ?? throw new ArgumentNullException(nameof(host));
        ArgumentException.ThrowIfNullOrWhiteSpace(externalRepositoryId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerOrNamespace);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);

        this.ExternalRepositoryId = externalRepositoryId.Trim();
        this.OwnerOrNamespace = ownerOrNamespace.Trim();
        this.ProjectPath = projectPath.Trim();
        this.RepositoryName = string.IsNullOrWhiteSpace(repositoryName)
            ? this.ExternalRepositoryId
            : repositoryName.Trim();
        this.ProjectDisplayName = string.IsNullOrWhiteSpace(projectDisplayName)
            ? null
            : projectDisplayName.Trim();
    }

    /// <summary>Gets the provider host reference.</summary>
    public ProviderHostRef Host { get; }

    /// <summary>Gets the external repository identifier (stable GUID or provider key, used for API calls).</summary>
    public string ExternalRepositoryId { get; }

    /// <summary>Gets the owner or namespace.</summary>
    public string OwnerOrNamespace { get; }

    /// <summary>Gets the project path.</summary>
    public string ProjectPath { get; }

    /// <summary>Gets the human-readable repository name, used for git remote URL construction.</summary>
    public string RepositoryName { get; }

    /// <summary>Gets the optional human-readable project name supplied by repository discovery.</summary>
    public string? ProjectDisplayName { get; }
}
