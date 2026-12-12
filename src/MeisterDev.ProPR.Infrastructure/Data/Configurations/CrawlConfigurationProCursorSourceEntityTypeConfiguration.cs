// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.
// This file implements commercial-only functionality. A commercial license is required to activate or use that functionality.

using MeisterDev.ProPR.Infrastructure.Data.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MeisterDev.ProPR.Infrastructure.Data.Configurations;

internal sealed class
    CrawlConfigurationProCursorSourceEntityTypeConfiguration : IEntityTypeConfiguration<
    CrawlConfigurationProCursorSourceRecord>
{
    public void Configure(EntityTypeBuilder<CrawlConfigurationProCursorSourceRecord> builder)
    {
        builder.ToTable("crawl_configuration_procursor_sources");

        builder.HasKey(link => new { link.CrawlConfigurationId, link.ProCursorSourceId });

        builder.Property(link => link.CrawlConfigurationId)
            .HasColumnName("crawl_configuration_id")
            .IsRequired();

        builder.Property(link => link.ProCursorSourceId)
            .HasColumnName("procursor_source_id")
            .IsRequired();

        builder.Property(link => link.CreatedAt)
            .HasColumnName("created_at")
            .IsRequired();

        builder.HasOne(link => link.CrawlConfiguration)
            .WithMany(config => config.ProCursorSources)
            .HasForeignKey(link => link.CrawlConfigurationId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(link => link.ProCursorSource)
            .WithMany()
            .HasForeignKey(link => link.ProCursorSourceId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(link => link.ProCursorSourceId)
            .HasDatabaseName("ix_crawl_configuration_procursor_sources_source_id");
    }
}
