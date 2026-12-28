// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Microsoft.AI.Foundry.Local;

public class FoundryLocalException : Exception
{
    public FoundryLocalException(string message)
        : base(message)
    {
    }
}

public sealed class DerivedFoundryLocalException : FoundryLocalException
{
    public DerivedFoundryLocalException(string message)
        : base(message)
    {
    }
}
