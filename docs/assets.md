# 预览、底图与第三方资源

[项目首页](../README.md) · [复现界面预览](validation.md#浏览器)

## 默认视图

[省份分组图](../wwwroot/tiles.js)按站点目录绘制 31 组模拟站点。每个点对应一个站号。每个六边形代表一组站点，位置和面积没有地理含义。站名、位置、订单与截图中的统计数字都是模拟值。

## 可选地理底图

原实验使用[阿里云 DataV.GeoAtlas](https://datav.aliyun.com/portal/school/atlas/atlas_publish)提供的 [areas_v3 省级 GeoJSON](https://geo.datav.aliyun.com/areas_v3/bound/100000_full.json)。请先了解[来源说明和使用条件](https://help.aliyun.com/zh/datav/datav-7-0/user-guide/datav-geoatlas-widgets/)。仓库没有收录这份边界数据，也不会自动下载它。

如有权在本地使用与原实验相同的文件，可在首次启动前从仓库根目录执行以下命令。将路径换为自己的文件路径。

```bash
python3 ops/install-map.py /path/to/100000_full.json
dotnet run --project tests/layout/StationSizing.csproj -c Release
```

安装程序先比对 SHA-256，只接受原实验使用的版本，已有文件不会被覆盖。如果数据源更新，保留默认分组视图即可。安装后，应用会在本地提供该文件，前端改用地理视图，服务端会在生成模拟坐标时检查省界。若之前已经构建镜像，需要重新构建应用。

两种视图的坐标采样会消耗不同数量的随机数，部分模拟站名和坐标也会不同。请在同一账本生命周期内固定视图和目录版本。不要提交本地 `wwwroot/china.json`。

## 依赖

前端使用 [SignalR JavaScript 客户端](../wwwroot/signalr.min.js)，随附[原许可文件](../wwwroot/signalr.LICENSE.txt)。后端包版本记录在 [packages.lock.json](../packages.lock.json)，容器镜像由 [Compose](../compose.yaml)、[基础设施](../infra)和[监控配置](../monitor)引用。
