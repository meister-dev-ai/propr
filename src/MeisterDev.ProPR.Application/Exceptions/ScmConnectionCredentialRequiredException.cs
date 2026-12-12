// Copyright (c) Meister DEV UG (haftungsbeschränkt).
// Licensed under the Elastic License 2.0. See LICENSE file in the project root for full license terms.

namespace MeisterDev.ProPR.Application.Exceptions;

/// <summary>Indicates that a provider connection needs a credential before activation.</summary>
public sealed class ScmConnectionCredentialRequiredException()
    : InvalidOperationException("Add a credential before activating this connection.");
