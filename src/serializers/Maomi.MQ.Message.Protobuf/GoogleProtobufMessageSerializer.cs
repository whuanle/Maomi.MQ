// <copyright file="GoogleProtobufMessageSerializer.cs" company="Maomi">
// Copyright (c) Maomi. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// Github link: https://github.com/whuanle/Maomi.MQ
// </copyright>

namespace Maomi.MQ;

/// <summary>
/// Unambiguous name for the Google.Protobuf serializer when both Protobuf packages are referenced.<br />
/// 同时引用两个 Protobuf 包时使用此名称指定 Google.Protobuf 实现.
/// </summary>
public sealed class GoogleProtobufMessageSerializer : ProtobufMessageSerializer
{
}
