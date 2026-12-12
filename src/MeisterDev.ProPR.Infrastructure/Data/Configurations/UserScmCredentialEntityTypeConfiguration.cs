// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class UserScmCredentialEntityTypeConfiguration : IEntityTypeConfiguration<UserScmCredentialRecord>
{
    public void Configure(EntityTypeBuilder<UserScmCredentialRecord> builder)
    {
        builder.ToTable("user_scm_credentials");
        builder.HasKey(credential => credential.Id);
        builder.Property(credential => credential.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(credential => credential.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(credential => credential.Provider).HasColumnName("provider").HasConversion<int>().IsRequired();
        builder.Property(credential => credential.HostBaseUrl).HasColumnName("host_base_url").HasMaxLength(512).IsRequired();
        builder.Property(credential => credential.ScopePath).HasColumnName("scope_path").HasMaxLength(512).IsRequired();
        builder.Property(credential => credential.DisplayName).HasColumnName("display_name").HasMaxLength(128).IsRequired();
        builder.Property(credential => credential.AccountLogin).HasColumnName("account_login").HasMaxLength(256).IsRequired();
        builder.Property(credential => credential.ProtectedToken).HasColumnName("protected_token").IsRequired();
        builder.Property(credential => credential.RepositorySelection)
            .HasColumnName("repository_selection")
            .HasConversion<int>()
            .IsRequired();
        builder.Property(credential => credential.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(credential => credential.UpdatedAt).HasColumnName("updated_at").IsRequired();
        builder.Property(credential => credential.LastVerifiedAt).HasColumnName("last_verified_at").IsRequired(false);
        builder.Property(credential => credential.LastVerificationError)
            .HasColumnName("last_verification_error")
            .HasMaxLength(1024)
            .IsRequired(false);

        builder.HasOne(credential => credential.User)
            .WithMany()
            .HasForeignKey(credential => credential.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(credential => credential.UserId).HasDatabaseName("ix_user_scm_credentials_user_id");
    }
}

internal sealed class UserScmCredentialRepositoryEntityTypeConfiguration : IEntityTypeConfiguration<UserScmCredentialRepositoryRecord>
{
    public void Configure(EntityTypeBuilder<UserScmCredentialRepositoryRecord> builder)
    {
        builder.ToTable("user_scm_credential_repositories");
        builder.HasKey(repository => new { repository.CredentialId, repository.ExternalRepositoryId });
        builder.Property(repository => repository.CredentialId).HasColumnName("credential_id").IsRequired();
        builder.Property(repository => repository.ExternalRepositoryId)
            .HasColumnName("external_repository_id")
            .HasMaxLength(256)
            .IsRequired();
        builder.Property(repository => repository.ProjectPath).HasColumnName("project_path").HasMaxLength(512).IsRequired();
        builder.Property(repository => repository.DisplayName).HasColumnName("display_name").HasMaxLength(256).IsRequired();

        builder.HasOne(repository => repository.Credential)
            .WithMany(credential => credential.Repositories)
            .HasForeignKey(repository => repository.CredentialId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
