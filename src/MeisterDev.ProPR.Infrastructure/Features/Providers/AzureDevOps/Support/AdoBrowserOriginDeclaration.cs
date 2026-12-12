// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

using MeisterDev.ProPR.Application.Interfaces;
using MeisterDev.ProPR.Domain.Enums;

namespace MeisterDev.ProPR.Infrastructure.Features.Providers.AzureDevOps.Support;

internal sealed record AdoBrowserOriginDeclaration() : ScmBrowserOriginDeclaration(
    ScmProvider.AzureDevOps,
    ["https://dev.azure.com"],
    [".visualstudio.com", ".gallerycdn.vsassets.io"]);
