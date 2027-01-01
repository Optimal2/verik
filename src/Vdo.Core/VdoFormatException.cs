// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

namespace Vdo.Core;

public sealed class VdoFormatException : Exception
{
    public VdoFormatException(string errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public VdoFormatException(string errorCode, string message, Exception innerException)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public string ErrorCode { get; }
}
