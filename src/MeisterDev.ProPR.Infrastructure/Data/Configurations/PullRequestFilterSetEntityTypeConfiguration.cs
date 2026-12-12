// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Features.PullRequestIndex;
using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class PullRequestFilterSetEntityTypeConfiguration : IEntityTypeConfiguration<PullRequestFilterSetRecord>
{
    public void Configure(EntityTypeBuilder<PullRequestFilterSetRecord> builder)
    {
        builder.ToTable("pull_request_filter_sets");
        builder.HasKey(set => set.Id);
        builder.Property(set => set.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(set => set.UserId).HasColumnName("user_id").IsRequired();
        builder.Property(set => set.ClientId).HasColumnName("client_id");
        builder.Property(set => set.Name).HasColumnName("name").HasMaxLength(PullRequestFilterSets.MaxNameLength).IsRequired();
        builder.Property(set => set.NameKey).HasColumnName("name_key").HasMaxLength(PullRequestFilterSets.MaxNameLength).IsRequired();
        builder.Property(set => set.Filters).HasColumnName("filters").HasColumnType("jsonb").IsRequired();
        builder.Property(set => set.CreatedAt).HasColumnName("created_at").IsRequired();
        builder.Property(set => set.UpdatedAt).HasColumnName("updated_at").IsRequired();

        // A filter set is data of its user, so it goes with the user. A set that names a client goes with the client,
        // and a tenant deletion deletes its clients.
        builder.HasOne(set => set.User)
            .WithMany()
            .HasForeignKey(set => set.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(set => set.Client)
            .WithMany()
            .HasForeignKey(set => set.ClientId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(set => new { set.UserId, set.NameKey }).IsUnique().HasDatabaseName("ux_pull_request_filter_sets_name");
        builder.HasIndex(set => set.ClientId).HasDatabaseName("ix_pull_request_filter_sets_client_id");
    }
}
