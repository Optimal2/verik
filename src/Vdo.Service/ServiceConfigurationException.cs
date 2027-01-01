// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Service;

public sealed class ServiceConfigurationException : Exception
{
    public ServiceConfigurationException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }
}
