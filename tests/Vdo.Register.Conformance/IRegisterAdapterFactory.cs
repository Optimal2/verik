// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

using Vdo.Core;
using Vdo.Register.Abstractions;

namespace Vdo.Register.Conformance;

public interface IRegisterAdapterFactory
{
    RegisterReference Register { get; }

    IRegister Create();
}
