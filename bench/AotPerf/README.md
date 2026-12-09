# AotPerf 夹具

AOT 生产模式性能对比夹具：Native AOT + 自包含发布，测量代码在两条臂之间逐字节相同（由调用方保证），
用于量化不同 TFM / SDK / ILCompiler 组合的生产模式差异。

## 历史结论（2026-12-09）

net10 vs net11 对比（CI 同 runner 交替 15 轮、奇偶换序消除起跑顺序偏差）：

- 时延中位比 **1.018**（net10 慢 1.8%），分配比 **1.000**；三次独立跑 1.018 / 1.019 / 1.018，确认非噪声。
- 自包含已验证：`ldd` 无 `libcoreclr` / `libhostfxr` / `libclrjit`，`strings` 内嵌 10.0.16 与 11.0.0。
- 跨 runner CPU 随机（EPYC 9V45/9V74/7763、Xeon 6975P-C/8370C），两次方向相反、幅度 30% 至 50%，
  跨机绝对值不可比，只可同 runner 交替比较。

该结论是 7.4.0「最低支持 .NET 10」决策的量化依据之一（runtime-async 实验特性换来约 1.8% 的 AOT 收益，
换取 LTS 覆盖不成立）。原 CI 入口 `.github/workflows/aot-perf.yml` 随 net10 分支退役一并归档
（2026-12-09，net10 分支已删除）。

## 手动运行

```bash
dotnet publish bench/AotPerf/AotPerf.csproj -c Release -r linux-x64 \
  --self-contained true -p:PublishAot=true -p:PublishTrimmed=true \
  -p:JsonSerializerIsReflectionEnabledByDefault=false -o artifacts/aot-perf
./artifacts/aot-perf/AotPerf
```

输出为 JSON（含 runtime / aot / cpuModel 字段），逐轮采集后在报告侧取中位。
