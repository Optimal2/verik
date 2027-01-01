// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Register.PostgreSql.Tests;

namespace Vdo.Acceptance.Tests;

public sealed class PostgreSqlFactAttribute : FactAttribute
{
    public PostgreSqlFactAttribute()
    {
        if (!PostgreSqlAvailability.IsAvailable)
        {
            Skip = PostgreSqlAvailability.UnavailableReason;
        }
    }
}
