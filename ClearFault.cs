namespace ProfControl
{
    public partial class VDA5050 : IAppScript
    {
        //报警属性由 RecvData 解析 state.errors 后写入，清除故障时同步本地清零
        static readonly string[] AgvAlarmPropertyNames = new string[]
        {
            "机器人tcp断联",
            "RTK数据断流",
            "RTK未收敛",
            "IO盒数据断流",
            "前车障碍物报警",
            "后车障碍物报警",
            "前车电机报警",
            "后车电机报警",
            "车轮识别超时",
        };

        static readonly object instantActionIdLock = new object();

        /// <summary>
        /// 下发清除故障指令（VDA5050 instantActions，actionType = clearErrors，无参数）到 ROS，
        /// 并立即清除该车本地报警指示，等待 ROS 后续 state 刷新。
        /// </summary>
        public bool SendClearFaults(IAgv agv, out string error)
        {
            error = null;
            if (agv == null)
            {
                error = "AGV 不能为空";
                return false;
            }

            var manufacturer = agv.GetValue<string>("manufacturer");
            var serialNumber = agv.GetValue<string>("serialNumber");
            var versionStr = agv.GetValue<string>("version");
            if (string.IsNullOrEmpty(manufacturer) || string.IsNullOrEmpty(serialNumber))
            {
                error = $"AGV {agv.Name} 缺少 manufacturer 或 serialNumber，无法下发";
                return false;
            }

            System.UInt32 actionIdValue;
            lock (instantActionIdLock)
            {
                actionIdValue = instantactionId++;
            }

            var jobj = new JObject();
            jobj.Add(new JProperty("headerId", actionIdValue));
            jobj.Add(new JProperty("timestamp", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.ffZ")));
            jobj.Add(new JProperty("version", versionStr));
            jobj.Add(new JProperty("manufacturer", manufacturer));
            jobj.Add(new JProperty("serialNumber", serialNumber));

            var jAction = new JObject();
            jAction.Add(new JProperty("actionType", "clearErrors"));
            jAction.Add(new JProperty("actionId", actionIdValue.ToString()));
            jAction.Add(new JProperty("actionDescription", string.Empty));
            jAction.Add(new JProperty("actionStatus", "WAITING"));
            jAction.Add(new JProperty("resultDescription", string.Empty));
            jAction.Add(new JProperty("actionParameters", new JArray()));

            var jActions = new JArray();
            jActions.Add(jAction);
            jobj.Add(new JProperty("actions", jActions));

            var jsonString = jobj.ToString();
            var data = Encoding.UTF8.GetBytes(jsonString);
            Tools.trace(jsonString);
            LogHelper.Log(string.Format("{0}---{1}", DateTime.Now.TimeOfDay.ToString(), jsonString), "instantActions");

            API.MQTTCSend(clientId, $"profcontrol/{versionStr}/{manufacturer}/{serialNumber}/instantActions", data, success =>
            {
                if (!success)
                    Tools.trace($"清除故障下发失败: {agv.Name}");
            });

            //立即清零本地报警指示，避免页面继续显示已清除的故障
            foreach (var propertyName in AgvAlarmPropertyNames)
            {
                agv.SetValue(propertyName, false);
            }

            return true;
        }

        /// <summary>
        /// BS 端接口：POST /api/vda5050/clearFaults
        /// 请求体 { "agvName": "..." }，agvName 为空时对全部 AGV 下发清除故障。
        /// </summary>
        public void ClearFaultApiInit()
        {
            API.Http("http://*:8088", app =>
            {
                app.SupportCORS(); // 允许前端跨域访问

                app.MapPost("/api/vda5050/clearFaults", async (HttpContext context) =>
                {
                    JObject jobj = null;
                    try { jobj = await context.AsJObject(); }
                    catch { }

                    string agvName = jobj?["agvName"]?.ToString();
                    var targets = string.IsNullOrWhiteSpace(agvName)
                        ? API.Agvs.ToList()
                        : API.Agvs.Where(a => a.Name == agvName.Trim()).ToList();

                    if (targets.Count == 0)
                    {
                        context.Response.StatusCode = 404;
                        return Results.Text(
                            new JObject { ["message"] = $"未找到 AGV：{agvName}" }.ToString(),
                            API.ContentTypeJson);
                    }

                    var results = new JArray();
                    foreach (var agv in targets)
                    {
                        string error;
                        bool success = SendClearFaults(agv, out error);
                        Tools.trace($"clearFaults: {agv.Name} 下发{(success ? "成功" : "失败：" + error)}");
                        results.Add(new JObject
                        {
                            ["agvName"] = agv.Name,
                            ["success"] = success,
                            ["message"] = success ? "clearErrors 已下发" : error,
                        });
                    }

                    bool allSuccess = results.All(r => r["success"]?.ToObject<bool>() == true);
                    if (!allSuccess)
                        context.Response.StatusCode = 500;

                    return Results.Text(
                        new JObject
                        {
                            ["message"] = allSuccess ? "ok" : "部分 AGV 下发失败",
                            ["results"] = results,
                        }.ToString(),
                        API.ContentTypeJson);
                });
            });
        }
    }
}
