using System;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace RevitAddin
{
    /// <summary>手动/半无头入口：在 Revit 内直接执行一次 request.json 建模</summary>
    [Transaction(TransactionMode.Manual)]
    [Regeneration(RegenerationOption.Manual)]
    public class RevitJsonRunCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                Document doc = commandData.Application.ActiveUIDocument != null
                    ? commandData.Application.ActiveUIDocument.Document
                    : commandData.Application.Application.Documents.Cast<Document>().FirstOrDefault();
                if (doc == null)
                {
                    message = "无活动文档";
                    return Result.Failed;
                }
                var result = RevitRunner.Run(doc);
                message = Convert.ToString(result["message"]);
                return string.Equals(Convert.ToString(result["status"]), "error") ? Result.Failed : Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                Config.Log("RevitJsonRun 异常: " + ex);
                return Result.Failed;
            }
        }
    }
}