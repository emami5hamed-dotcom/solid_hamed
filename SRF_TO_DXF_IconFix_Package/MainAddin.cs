
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using System.IO;
using System.Globalization;
using System.Text;
using Microsoft.Win32;

using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;
using SolidWorks.Interop.swpublished;

namespace SRFAddin
{
    [ComVisible(true)]
    [Guid("A71F4B22-6C91-4E51-9B83-2A7D8F310001")]
    [ProgId("SRF.SolidWorksAddin")]
    public class MainAddin : ISwAddin
    {
        private ISldWorks swApp;
        private ICommandManager cmdMgr;
        private ICommandGroup cmdGroup;
        private int cookie;

        // State shared only while the combined Export + Nesting command runs.
        private bool combinedWorkflowMode;
        private bool combinedSelectionConfirmed;
        private List<string> combinedExportedDxfPaths = new List<string>();
        private List<string> combinedExportErrors = new List<string>();
        private List<PartGroup> combinedAssemblyGroups = new List<PartGroup>();

        private const int CommandGroupID = 102;
        private const int LegacyCommandGroupID = 101;

        public bool ConnectToSW(object ThisSW, int Cookie)
        {
            try
            {
                swApp = (ISldWorks)ThisSW;
                cookie = Cookie;

                swApp.SetAddinCallbackInfo(0, this, cookie);
                cmdMgr = swApp.GetCommandManager(cookie);

                // Remove old and current cached command groups so SolidWorks reloads the new icon resources.
                try { cmdMgr.RemoveCommandGroup2(LegacyCommandGroupID, false); } catch { }
                try { cmdMgr.RemoveCommandGroup2(CommandGroupID, false); } catch { }

                int errors = 0;

                cmdGroup = cmdMgr.CreateCommandGroup2(
                    CommandGroupID,
                    "TO DXF",
                    "SRF - DXF Export and Sheet Nesting",
                    "TO DXF",
                    -1,
                    true,
                    ref errors
                );

                // Multi-resolution icon files may be placed either in an Icons subfolder
                // beside SRFAddin.dll or directly beside the DLL. For this CommandGroup
                // there is one command, so each IconList image contains one icon.
                string addinFolder = Path.GetDirectoryName(
                    System.Reflection.Assembly.GetExecutingAssembly().Location);
                string[] iconNames = new string[]
                {
                    "SRF_To_DXF_20.png",
                    "SRF_To_DXF_32.png",
                    "SRF_To_DXF_40.png",
                    "SRF_To_DXF_64.png",
                    "SRF_To_DXF_96.png",
                    "SRF_To_DXF_128.png"
                };

                string iconFolder = Path.Combine(addinFolder, "Icons");
                bool iconsFound = true;
                for (int i = 0; i < iconNames.Length; i++)
                {
                    if (!File.Exists(Path.Combine(iconFolder, iconNames[i])))
                    {
                        iconsFound = false;
                        break;
                    }
                }

                if (!iconsFound)
                {
                    iconFolder = addinFolder;
                    iconsFound = true;
                    for (int i = 0; i < iconNames.Length; i++)
                    {
                        if (!File.Exists(Path.Combine(iconFolder, iconNames[i])))
                        {
                            iconsFound = false;
                            break;
                        }
                    }
                }

                if (iconsFound)
                {
                    string[] srfToDxfIcons = new string[iconNames.Length];
                    for (int i = 0; i < iconNames.Length; i++)
                        srfToDxfIcons[i] = Path.Combine(iconFolder, iconNames[i]);

                    cmdGroup.IconList = srfToDxfIcons;
                    cmdGroup.MainIconList = srfToDxfIcons;
                }
                else
                {
                    MessageBox.Show(
                        "فایل‌های آیکون TO DXF پیدا نشدند. پوشه Icons را کنار SRFAddin.dll کپی کنید.",
                        "SRF - آیکون TO DXF",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Warning);
                }

                cmdGroup.AddCommandItem2(
                    "TO DXF",
                    -1,
                    "تبدیل قطعات به DXF سه‌لایه و چیدمان خودکار ورق",
                    "TO DXF - Export and Nesting",
                    0,
                    "SRF_ConvertAndNestButton",
                    "",
                    0,
                    (int)swCommandItemType_e.swMenuItem |
                    (int)swCommandItemType_e.swToolbarItem
                );

                cmdGroup.HasMenu = true;
                cmdGroup.HasToolbar = true;
                cmdGroup.Activate();

                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.ToString(), "SRF - خطای اتصال");
                return false;
            }
        }

        public bool DisconnectFromSW()
        {
            try
            {
                if (cmdMgr != null)
                    cmdMgr.RemoveCommandGroup(CommandGroupID);
            }
            catch
            {
            }

            cmdGroup = null;
            cmdMgr = null;
            swApp = null;

            return true;
        }

        private class PartGroup
        {
            public string Key;
            public string Path;
            public string Configuration;
            public string Title;
            public ModelDoc2 Model;
            public List<Component2> Components;
            public bool IsSheetMetal;
            public double Thickness;

            public PartGroup()
            {
                Components = new List<Component2>();
            }
        }

        private bool IsSheetMetalPart(ModelDoc2 part)
        {
            if (part == null)
                return false;

            try
            {
                Feature feature = part.FirstFeature() as Feature;

                while (feature != null)
                {
                    string type = feature.GetTypeName2();

                    if (type == "SheetMetal" ||
                        type == "SMBaseFlange")
                        return true;

                    feature = feature.GetNextFeature() as Feature;
                }
            }
            catch
            {
            }

            return false;
        }

        private double GetSheetMetalThickness(ModelDoc2 part)
        {
            if (part == null)
                return 0;

            try
            {
                Feature feature = part.FirstFeature() as Feature;

                while (feature != null)
                {
                    if (feature.GetTypeName2() == "SheetMetal")
                    {
                        SheetMetalFeatureData data =
                            feature.GetDefinition() as SheetMetalFeatureData;

                        if (data != null)
                            return data.Thickness * 1000.0;
                    }

                    feature = feature.GetNextFeature() as Feature;
                }
            }
            catch
            {
            }

            return 0;
        }

        private List<PartGroup> GetAssemblyGroups(AssemblyDoc assembly)
        {
            List<PartGroup> groups = new List<PartGroup>();

            object componentsObject = assembly.GetComponents(false);

            if (componentsObject == null)
                return groups;

            object[] components = componentsObject as object[];

            if (components == null)
                return groups;

            Dictionary<string, PartGroup> map =
                new Dictionary<string, PartGroup>(
                    StringComparer.OrdinalIgnoreCase
                );

            foreach (object item in components)
            {
                Component2 component = item as Component2;

                if (component == null)
                    continue;

                ModelDoc2 model = component.GetModelDoc2() as ModelDoc2;

                if (model == null)
                    continue;

                string path = component.GetPathName();
                string config = component.ReferencedConfiguration;

                if (String.IsNullOrEmpty(config))
                    config = "";

                string key;

                if (!String.IsNullOrEmpty(path))
                    key = path + "|" + config;
                else
                    key = model.GetTitle() + "|" + config;

                PartGroup group;

                if (!map.TryGetValue(key, out group))
                {
                    group = new PartGroup();

                    group.Key = key;
                    group.Path = path;
                    group.Configuration = config;
                    group.Title = model.GetTitle();
                    group.Model = model;

                    group.IsSheetMetal = IsSheetMetalPart(model);

                    if (group.IsSheetMetal)
                        group.Thickness = GetSheetMetalThickness(model);

                    map.Add(key, group);
                    groups.Add(group);
                }

                group.Components.Add(component);
            }

            return groups;
        }

        public void SRF_TestButton()
        {
            ModelDoc2 activeModel = swApp.ActiveDoc as ModelDoc2;

            if (activeModel == null)
            {
                MessageBox.Show("هیچ فایلی در SolidWorks باز نیست.");
                return;
            }

            if (activeModel.GetType() !=
                (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                MessageBox.Show("ابتدا یک اسمبلی را باز کنید.");
                return;
            }

            AssemblyDoc assembly = activeModel as AssemblyDoc;

            if (assembly == null)
                return;

            List<PartGroup> groups = GetAssemblyGroups(assembly);

            if (groups.Count == 0)
            {
                MessageBox.Show(
                    "هیچ قطعه قابل شناسایی در اسمبلی پیدا نشد."
                );
                return;
            }

            if (combinedWorkflowMode)
                combinedAssemblyGroups = groups;

            using (Form form = new Form())
            {
                form.Text = combinedWorkflowMode
                    ? "SRF - انتخاب قطعات برای تبدیل و چیدمان"
                    : "SRF - انتخاب قطعات";
                form.Width = 850;
                form.Height = 600;
                form.StartPosition = FormStartPosition.CenterScreen;

                Label info = new Label();

                info.Left = 15;
                info.Top = 10;
                info.Width = 800;
                info.Height = 30;
                info.Text = "قطعات موردنظر را انتخاب کنید:";

                CheckedListBox list = new CheckedListBox();

                list.Left = 15;
                list.Top = 45;
                list.Width = 800;
                list.Height = 420;
                list.CheckOnClick = true;
                list.HorizontalScrollbar = true;

                foreach (PartGroup group in groups)
                {
                    string status;

                    if (group.IsSheetMetal)
                    {
                        status = "[ورق کاری] ضخامت: " +
                            group.Thickness.ToString("0.##") + " mm";
                    }
                    else
                    {
                        status = "[غیر ورق کاری / تشخیص داده نشده]";
                    }

                    string row =
                        group.Title +
                        " | تعداد: " + group.Components.Count +
                        " | " + status;

                    list.Items.Add(row, group.IsSheetMetal);
                }

                Button selectAll = new Button();
                selectAll.Text = "انتخاب همه";
                selectAll.Left = 15;
                selectAll.Top = 480;
                selectAll.Width = 120;

                Button deselectAll = new Button();
                deselectAll.Text = "حذف انتخاب همه";
                deselectAll.Left = 145;
                deselectAll.Top = 480;
                deselectAll.Width = 140;

                Button confirm = new Button();
                confirm.Text = combinedWorkflowMode
                    ? "تبدیل DXF و ادامه Nesting"
                    : "تأیید و خروجی DXF";
                confirm.Left = 575;
                confirm.Top = 480;
                confirm.Width = 150;

                Button cancel = new Button();
                cancel.Text = "انصراف";
                cancel.Left = 735;
                cancel.Top = 480;
                cancel.Width = 80;

                selectAll.Click += delegate
                {
                    for (int i = 0; i < list.Items.Count; i++)
                        list.SetItemChecked(i, true);
                };

                deselectAll.Click += delegate
                {
                    for (int i = 0; i < list.Items.Count; i++)
                        list.SetItemChecked(i, false);
                };

                confirm.Click += delegate
                {
                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };

                cancel.Click += delegate
                {
                    form.DialogResult = DialogResult.Cancel;
                    form.Close();
                };

                form.Controls.Add(info);
                form.Controls.Add(list);
                form.Controls.Add(selectAll);
                form.Controls.Add(deselectAll);
                form.Controls.Add(confirm);
                form.Controls.Add(cancel);

                DialogResult result = form.ShowDialog();

                if (result != DialogResult.OK)
                    return;

                List<PartGroup> selectedGroups =
                    new List<PartGroup>();

                for (int i = 0; i < list.Items.Count; i++)
                {
                    if (list.GetItemChecked(i))
                        selectedGroups.Add(groups[i]);
                }

                if (selectedGroups.Count == 0)
                {
                    MessageBox.Show("هیچ قطعه‌ای انتخاب نشده است.");
                    return;
                }

                if (combinedWorkflowMode)
                    combinedSelectionConfirmed = true;

                ExportSelectedGroups(selectedGroups);
            }
        }

        public void SRF_ConvertAndNestButton()
        {
            combinedSelectionConfirmed = false;
            combinedExportedDxfPaths = new List<string>();
            combinedExportErrors = new List<string>();
            combinedAssemblyGroups = new List<PartGroup>();
            combinedWorkflowMode = true;

            try
            {
                // Reuse the existing assembly/part selection dialog and export path.
                SRF_TestButton();
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "خطا در مرحله انتخاب و تبدیل DXF:\n" + ex.ToString(),
                    "SRF - تبدیل و چیدمان"
                );
                return;
            }
            finally
            {
                combinedWorkflowMode = false;
            }

            // Cancel in the selection dialog means the whole workflow is canceled.
            if (!combinedSelectionConfirmed)
                return;

            if (combinedExportedDxfPaths == null || combinedExportedDxfPaths.Count == 0)
            {
                string detail = "هیچ فایل DXF موفقی برای ورود به Nesting ساخته نشد.";
                if (combinedExportErrors != null && combinedExportErrors.Count > 0)
                {
                    detail += "\n\nجزئیات:\n";
                    foreach (string item in combinedExportErrors)
                        detail += "- " + item + "\n";
                }
                MessageBox.Show(detail, "SRF - تبدیل و چیدمان",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Feed only files generated successfully in this run to Nesting.
            StartNestingWithFiles(
                combinedExportedDxfPaths.ToArray(),
                combinedAssemblyGroups,
                combinedExportErrors
            );
        }

        private string SafeFileName(string name)
        {
            if (String.IsNullOrEmpty(name))
                name = "Part";

            char[] invalid = Path.GetInvalidFileNameChars();

            foreach (char c in invalid)
                name = name.Replace(c, '_');

            return name.Trim();
        }

        private bool ExportFlatPatternDXF(
            ModelDoc2 part,
            string outputPath,
            string configuration,
            out string error)
        {
            error = "";

            if (part == null)
            {
                error = "مدل قطعه در دسترس نیست.";
                return false;
            }

            string modelPath = part.GetPathName();

            if (String.IsNullOrEmpty(modelPath))
            {
                error = "مسیر فایل قطعه مشخص نیست.";
                return false;
            }

            ModelDoc2 previousActive = swApp.ActiveDoc as ModelDoc2;
            ModelDoc2 targetPart = null;
            string previousConfiguration = "";

            try
            {
                // سند را با مسیر کامل پیدا می‌کنیم؛ اگر باز نیست، آن را باز می‌کنیم.
                targetPart =
                    swApp.GetOpenDocumentByName(modelPath) as ModelDoc2;

                if (targetPart == null)
                {
                    int openErrors = 0;
                    int openWarnings = 0;

                    targetPart = swApp.OpenDoc6(
                        modelPath,
                        (int)swDocumentTypes_e.swDocPART,
                        (int)swOpenDocOptions_e.swOpenDocOptions_Silent,
                        "",
                        ref openErrors,
                        ref openWarnings
                    ) as ModelDoc2;

                    if (targetPart == null)
                    {
                        error = "باز کردن فایل ناموفق بود. کد خطا: " +
                            openErrors + " | هشدار: " + openWarnings;
                        return false;
                    }
                }

                int activationErrors = 0;

                ModelDoc2 activePart =
                    swApp.ActivateDoc3(
                        targetPart.GetTitle(),
                        false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                        ref activationErrors
                    ) as ModelDoc2;

                if (activePart == null)
                {
                    error = "فعال‌سازی سند ناموفق بود. کد خطا: " +
                        activationErrors;
                    return false;
                }

                targetPart = activePart;

                if (activePart.GetType() !=
                    (int)swDocumentTypes_e.swDocPART)
                {
                    error = "سند فعال‌شده از نوع Part نیست.";
                    return false;
                }

                // اطمینان از اینکه سند فعال‌شده همان فایل موردنظر است.
                string activePath = activePart.GetPathName();

                if (String.IsNullOrEmpty(activePath) ||
                    !String.Equals(
                        Path.GetFullPath(activePath),
                        Path.GetFullPath(modelPath),
                        StringComparison.OrdinalIgnoreCase))
                {
                    error = "سند فعال‌شده با مسیر قطعه موردنظر مطابقت ندارد." +
                        "\nمسیر موردنظر: " + modelPath +
                        "\nمسیر فعال‌شده: " + activePath;
                    return false;
                }

                ConfigurationManager configManager =
                    activePart.ConfigurationManager;

                if (configManager != null &&
                    configManager.ActiveConfiguration != null)
                {
                    previousConfiguration =
                        configManager.ActiveConfiguration.Name;
                }

                // نام واقعی پیکربندی را از فهرست پیکربندی‌های فایل پیدا می‌کنیم.
                string actualConfiguration = configuration;

                if (!String.IsNullOrEmpty(configuration))
                {
                    object namesObject = activePart.GetConfigurationNames();
                    object[] configurationNames = namesObject as object[];
                    bool configurationExists = false;

                    if (configurationNames != null)
                    {
                        foreach (object nameObject in configurationNames)
                        {
                            string name = nameObject as string;

                            if (!String.IsNullOrEmpty(name) &&
                                String.Equals(
                                    name,
                                    configuration,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                actualConfiguration = name;
                                configurationExists = true;
                                break;
                            }
                        }
                    }

                    if (!configurationExists)
                    {
                        string availableNames = "";

                        if (configurationNames != null)
                        {
                            foreach (object nameObject in configurationNames)
                            {
                                string name = nameObject as string;

                                if (!String.IsNullOrEmpty(name))
                                    availableNames += "\n- " + name;
                            }
                        }

                        error = "پیکربندی در فایل قطعه پیدا نشد: " +
                            configuration +
                            "\nپیکربندی‌های موجود:" +
                            (String.IsNullOrEmpty(availableNames)
                                ? "\n(فهرست پیکربندی‌ها دریافت نشد)"
                                : availableNames);
                        return false;
                    }

                    bool alreadyActive =
                        String.Equals(
                            previousConfiguration,
                            actualConfiguration,
                            StringComparison.OrdinalIgnoreCase
                        );

                    if (!alreadyActive)
                    {
                        bool configResult =
                            activePart.ShowConfiguration2(actualConfiguration);

                        if (!configResult)
                        {
                            error = "فعال‌سازی پیکربندی ناموفق بود: " +
                                actualConfiguration +
                                "\nپیکربندی در فهرست فایل وجود دارد، اما SolidWorks آن را فعال نکرد.";
                            return false;
                        }
                    }
                }

                activePart.ForceRebuild3(false);

                PartDoc partDoc = activePart as PartDoc;

                if (partDoc == null)
                {
                    error = "دسترسی به PartDoc ناموفق بود.";
                    return false;
                }

                double[] alignmentArray = new double[12];

                alignmentArray[0] = 0;
                alignmentArray[1] = 0;
                alignmentArray[2] = 0;

                alignmentArray[3] = 1;
                alignmentArray[4] = 0;
                alignmentArray[5] = 0;

                alignmentArray[6] = 0;
                alignmentArray[7] = 1;
                alignmentArray[8] = 0;

                alignmentArray[9] = 0;
                alignmentArray[10] = 0;
                alignmentArray[11] = 1;

                object geometryAlignment = alignmentArray;

                // Export the flat-pattern contour and bend lines in separate passes.
                // This is intentional: a combined SolidWorks export can place both
                // kinds of entities on layer "0", making later layer-name guessing
                // unable to distinguish CUT from BEND reliably.
                // SheetMetalOptions bit 1 (1) = flat-pattern geometry only.
                bool geometryResult = partDoc.ExportToDWG2(
                    outputPath,
                    modelPath,
                    (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                    true,
                    geometryAlignment,
                    false,
                    false,
                    1,
                    null
                );

                if (!geometryResult)
                {
                    error = "خروجی هندسه تخت از SolidWorks ناموفق بود.";
                    return false;
                }

                if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                {
                    error = "فایل DXF هندسه تخت ساخته نشد یا خالی است.";
                    return false;
                }

                string bendTempPath = Path.Combine(
                    Path.GetDirectoryName(outputPath),
                    Path.GetFileNameWithoutExtension(outputPath) + "_SRF_BEND_TMP.dxf");

                try
                {
                    if (File.Exists(bendTempPath))
                        File.Delete(bendTempPath);

                    // SheetMetalOptions bit 3 (4) = bend lines only.
                    // A fresh alignment array guarantees the same flat-pattern frame.
                    double[] bendAlignmentArray = new double[12];
                    bendAlignmentArray[3] = 1;
                    bendAlignmentArray[7] = 1;
                    bendAlignmentArray[11] = 1;
                    object bendAlignment = bendAlignmentArray;

                    bool bendResult = partDoc.ExportToDWG2(
                        bendTempPath,
                        modelPath,
                        (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                        true,
                        bendAlignment,
                        false,
                        false,
                        4,
                        null
                    );

                    if (!bendResult)
                    {
                        error = "استخراج خطوط خم از SolidWorks ناموفق بود؛ برای جلوگیری از خروجی ناقص، فایل قطعه ساخته نشد.";
                        return false;
                    }

                    if (!File.Exists(bendTempPath) ||
                        new FileInfo(bendTempPath).Length == 0)
                    {
                        error = "SolidWorks موفق به ساخت فایل موقت خطوط خم نشد؛ برای جلوگیری از تبدیل اشتباه خطوط خم به CUT، خروجی متوقف شد.";
                        return false;
                    }

                    int appendedBendEntities;
                    if (!AppendDxfEntitiesOnLayer(
                        outputPath, bendTempPath, "BEND",
                        out appendedBendEntities, out error))
                        return false;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(bendTempPath))
                            File.Delete(bendTempPath);
                    }
                    catch
                    {
                    }
                }

                // SheetMetalOptions bit 4 (8) = sketches only. Export in a separate
                // pass so sketch entities can be assigned to OTHER without guessing.
                string sketchTempPath = Path.Combine(
                    Path.GetDirectoryName(outputPath),
                    Path.GetFileNameWithoutExtension(outputPath) + "_SRF_OTHER_TMP.dxf");

                try
                {
                    if (File.Exists(sketchTempPath))
                        File.Delete(sketchTempPath);

                    double[] sketchAlignmentArray = new double[12];
                    sketchAlignmentArray[3] = 1;
                    sketchAlignmentArray[7] = 1;
                    sketchAlignmentArray[11] = 1;
                    object sketchAlignment = sketchAlignmentArray;

                    bool sketchResult = partDoc.ExportToDWG2(
                        sketchTempPath,
                        modelPath,
                        (int)swExportToDWG_e.swExportToDWG_ExportSheetMetal,
                        true,
                        sketchAlignment,
                        false,
                        false,
                        8,
                        null
                    );

                    // A valid sheet-metal part may contain no exportable sketches.
                    // In that case the geometry and bend DXFs remain valid.
                    if (sketchResult && File.Exists(sketchTempPath) &&
                        new FileInfo(sketchTempPath).Length > 0)
                    {
                        int appendedSketchEntities;
                        if (!AppendDxfEntitiesOnLayer(
                            outputPath, sketchTempPath, "OTHER",
                            out appendedSketchEntities, out error))
                            return false;
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(sketchTempPath))
                            File.Delete(sketchTempPath);
                    }
                    catch
                    {
                    }
                }

                // Geometry from pass 1 is CUT, pass 2 is BEND, and pass 3 is OTHER.
                if (!ApplySrfDxfLayerStandards(outputPath, out error))
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                error = ex.ToString();
                return false;
            }
            finally
            {
                if (targetPart != null &&
                    !String.IsNullOrEmpty(previousConfiguration))
                {
                    try
                    {
                        targetPart.ShowConfiguration2(previousConfiguration);
                        targetPart.ForceRebuild3(false);
                    }
                    catch
                    {
                    }
                }

                if (previousActive != null)
                {
                    try
                    {
                        int restoreErrors = 0;

                        swApp.ActivateDoc3(
                            previousActive.GetTitle(),
                            false,
                            (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                            ref restoreErrors
                        );
                    }
                    catch
                    {
                    }
                }
            }
        }

        // Appends every entity from sourceDxfPath to targetDxfPath and forces
        // that entity onto the requested layer. Used for the separate SolidWorks
        // bend-only export so bend lines cannot be misclassified as CUT.
        // Appends only entities which are not already present in the target DXF.
        // SolidWorks may include flat-pattern geometry again in bend/sketch-only
        // exports. Geometry signatures prevent CUT contours from being duplicated
        // onto BEND or OTHER while retaining genuinely new bend/sketch entities.
        private bool AppendDxfEntitiesOnLayer(
            string targetDxfPath,
            string sourceDxfPath,
            string targetLayer,
            out int appendedEntityCount,
            out string error)
        {
            appendedEntityCount = 0;
            error = "";

            try
            {
                List<DxfPair> targetPairs = ReadDxfPairsForMerge(targetDxfPath);
                List<DxfPair> sourcePairs = ReadDxfPairsForMerge(sourceDxfPath);

                int targetStart;
                int targetEnd;
                int sourceStart;
                int sourceEnd;

                if (!TryFindDxfEntitiesSection(targetPairs, out targetStart, out targetEnd))
                {
                    error = "بخش ENTITIES در DXF مقصد پیدا نشد.";
                    return false;
                }

                if (!TryFindDxfEntitiesSection(sourcePairs, out sourceStart, out sourceEnd))
                {
                    error = "بخش ENTITIES در DXF موقت پیدا نشد.";
                    return false;
                }

                List<List<DxfPair>> targetBlocks = SplitDxfEntityBlocks(
                    targetPairs, targetStart, targetEnd);
                List<List<DxfPair>> sourceBlocks = SplitDxfEntityBlocks(
                    sourcePairs, sourceStart, sourceEnd);

                HashSet<string> existingSignatures = new HashSet<string>(
                    StringComparer.Ordinal);

                for (int i = 0; i < targetBlocks.Count; i++)
                {
                    string signature = BuildDxfEntitySignature(targetBlocks[i]);
                    if (!String.IsNullOrEmpty(signature))
                        existingSignatures.Add(signature);
                }

                List<DxfPair> newEntities = new List<DxfPair>();
                int layerColor = GetSrfLayerColor(targetLayer);

                for (int i = 0; i < sourceBlocks.Count; i++)
                {
                    List<DxfPair> block = sourceBlocks[i];
                    string signature = BuildDxfEntitySignature(block);

                    if (!String.IsNullOrEmpty(signature) &&
                        existingSignatures.Contains(signature))
                    {
                        continue;
                    }

                    // Set layer and ACI color on every record in a classic POLYLINE
                    // block (POLYLINE, VERTEX records, and SEQEND), not only the header.
                    for (int j = 0; j < block.Count; j++)
                    {
                        DxfPair pair = block[j];
                        if (pair.Code == 0)
                        {
                            newEntities.Add(new DxfPair(0, pair.Value));
                            newEntities.Add(new DxfPair(8, targetLayer));
                            newEntities.Add(new DxfPair(62, layerColor.ToString(
                                CultureInfo.InvariantCulture)));
                        }
                        else if (pair.Code == 8 || pair.Code == 62 ||
                                 pair.Code == 420 || pair.Code == 430)
                        {
                            // Strip source layer and explicit colors; SRF layer wins.
                            continue;
                        }
                        else
                        {
                            newEntities.Add(new DxfPair(pair.Code, pair.Value));
                        }
                    }

                    if (!String.IsNullOrEmpty(signature))
                        existingSignatures.Add(signature);
                    appendedEntityCount++;
                }

                if (newEntities.Count == 0)
                    return true;

                targetPairs.InsertRange(targetEnd, newEntities);

                using (StreamWriter writer = new StreamWriter(
                    targetDxfPath, false, Encoding.ASCII))
                {
                    foreach (DxfPair pair in targetPairs)
                        WriteDxfPair(writer, pair.Code, pair.Value);
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "ادغام و حذف موجودیت‌های تکراری در لایه " + targetLayer +
                    " ناموفق بود: " + ex.Message;
                return false;
            }
        }

        // Returns DXF entity blocks. Classic POLYLINE is grouped with its VERTEX
        // records and SEQEND so duplicate checks compare the complete polyline.
        private List<List<DxfPair>> SplitDxfEntityBlocks(
            List<DxfPair> pairs, int entityStart, int entityEnd)
        {
            List<List<DxfPair>> blocks = new List<List<DxfPair>>();
            int i = entityStart;

            while (i < entityEnd)
            {
                if (pairs[i].Code != 0)
                {
                    i++;
                    continue;
                }

                List<DxfPair> block = new List<DxfPair>();
                string entityType = (pairs[i].Value ?? "").ToUpperInvariant();
                block.Add(new DxfPair(0, pairs[i].Value));
                i++;

                if (entityType == "POLYLINE")
                {
                    bool finished = false;
                    while (i < entityEnd && !finished)
                    {
                        if (pairs[i].Code == 0)
                        {
                            string childType = (pairs[i].Value ?? "").ToUpperInvariant();
                            if (childType == "VERTEX" || childType == "SEQEND")
                            {
                                block.Add(new DxfPair(0, pairs[i].Value));
                                i++;
                                while (i < entityEnd && pairs[i].Code != 0)
                                {
                                    block.Add(new DxfPair(pairs[i].Code, pairs[i].Value));
                                    i++;
                                }
                                if (childType == "SEQEND")
                                    finished = true;
                            }
                            else
                            {
                                finished = true;
                            }
                        }
                        else
                        {
                            block.Add(new DxfPair(pairs[i].Code, pairs[i].Value));
                            i++;
                        }
                    }
                }
                else
                {
                    while (i < entityEnd && pairs[i].Code != 0)
                    {
                        block.Add(new DxfPair(pairs[i].Code, pairs[i].Value));
                        i++;
                    }
                }

                blocks.Add(block);
            }

            return blocks;
        }

        // Creates a stable geometry-only signature, ignoring DXF handle, owner,
        // layer and color properties. Floating-point values are rounded to 6 decimals.
        private string BuildDxfEntitySignature(List<DxfPair> block)
        {
            if (block == null || block.Count == 0)
                return "";

            string type = (block[0].Value ?? "").ToUpperInvariant();
            if (type == "LINE")
            {
                double x1 = GetDxfPairNumber(block, 10, 0.0);
                double y1 = GetDxfPairNumber(block, 20, 0.0);
                double z1 = GetDxfPairNumber(block, 30, 0.0);
                double x2 = GetDxfPairNumber(block, 11, 0.0);
                double y2 = GetDxfPairNumber(block, 21, 0.0);
                double z2 = GetDxfPairNumber(block, 31, 0.0);

                string point1 = NormalizeSignatureNumber(x1) + "," +
                    NormalizeSignatureNumber(y1) + "," + NormalizeSignatureNumber(z1);
                string point2 = NormalizeSignatureNumber(x2) + "," +
                    NormalizeSignatureNumber(y2) + "," + NormalizeSignatureNumber(z2);

                if (String.CompareOrdinal(point1, point2) > 0)
                {
                    string swap = point1;
                    point1 = point2;
                    point2 = swap;
                }
                return "LINE|" + point1 + "|" + point2;
            }

            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < block.Count; i++)
            {
                DxfPair pair = block[i];
                if (pair.Code == 5 || pair.Code == 105 || pair.Code == 330 ||
                    pair.Code == 360 || pair.Code == 8 || pair.Code == 6 ||
                    pair.Code == 62 || pair.Code == 420 || pair.Code == 430 ||
                    pair.Code == 370 || pair.Code == 67 || pair.Code == 410 ||
                    pair.Code == 100 || pair.Code == 101 || pair.Code == 102)
                    continue;

                builder.Append(pair.Code.ToString(CultureInfo.InvariantCulture));
                builder.Append(':');
                if (pair.Code == 0)
                    builder.Append((pair.Value ?? "").ToUpperInvariant());
                else
                    builder.Append(NormalizeSignatureValue(pair.Value));
                builder.Append('|');
            }
            return builder.ToString();
        }

        private double GetDxfPairNumber(
            List<DxfPair> pairs, int code, double defaultValue)
        {
            for (int i = 0; i < pairs.Count; i++)
            {
                if (pairs[i].Code == code)
                {
                    double parsed;
                    if (Double.TryParse(pairs[i].Value,
                        NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) &&
                        !Double.IsNaN(parsed) && !Double.IsInfinity(parsed))
                        return parsed;
                    return defaultValue;
                }
            }
            return defaultValue;
        }

        private string NormalizeSignatureValue(string value)
        {
            double number;
            if (Double.TryParse(value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out number) &&
                !Double.IsNaN(number) && !Double.IsInfinity(number))
                return NormalizeSignatureNumber(number);
            return value ?? "";
        }

        private string NormalizeSignatureNumber(double value)
        {
            return Math.Round(value, 6).ToString(
                "0.######", CultureInfo.InvariantCulture);
        }

        private List<DxfPair> ReadDxfPairsForMerge(string path)
        {
            string[] lines = File.ReadAllLines(path);
            if (lines.Length < 4 || (lines.Length % 2) != 0)
                throw new InvalidDataException("ساختار DXF ناقص است: " + path);

            List<DxfPair> pairs = new List<DxfPair>();
            for (int i = 0; i + 1 < lines.Length; i += 2)
            {
                int code;
                if (!Int32.TryParse(lines[i].Trim().Trim('\uFEFF'),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out code))
                    throw new InvalidDataException("کد گروه DXF نامعتبر است: " + lines[i]);
                pairs.Add(new DxfPair(code, lines[i + 1].Trim()));
            }
            return pairs;
        }

        private bool TryFindDxfEntitiesSection(
            List<DxfPair> pairs, out int entityStart, out int entityEnd)
        {
            entityStart = -1;
            entityEnd = -1;

            for (int i = 0; i + 1 < pairs.Count; i++)
            {
                if (pairs[i].Code == 0 &&
                    String.Equals(pairs[i].Value, "SECTION", StringComparison.OrdinalIgnoreCase) &&
                    pairs[i + 1].Code == 2 &&
                    String.Equals(pairs[i + 1].Value, "ENTITIES", StringComparison.OrdinalIgnoreCase))
                {
                    entityStart = i + 2;
                    for (int j = entityStart; j < pairs.Count; j++)
                    {
                        if (pairs[j].Code == 0 &&
                            String.Equals(pairs[j].Value, "ENDSEC", StringComparison.OrdinalIgnoreCase))
                        {
                            entityEnd = j;
                            return true;
                        }
                    }
                    return false;
                }
            }
            return false;
        }

        private List<string> SaveAndCloseOtherDocuments(
            ModelDoc2 mainAssembly)
        {
            List<string> closeErrors = new List<string>();

            if (mainAssembly == null)
            {
                closeErrors.Add(
                    "سند اسمبلی اصلی شناسایی نشد؛ هیچ سندی بسته نشد."
                );
                return closeErrors;
            }

            string mainAssemblyPath = mainAssembly.GetPathName();
            string mainAssemblyTitle = mainAssembly.GetTitle();

            // ابتدا اسمبلی اصلی را فعال می‌کنیم.
            try
            {
                int activationErrors = 0;

                ModelDoc2 activatedAssembly =
                    swApp.ActivateDoc3(
                        mainAssemblyTitle,
                        false,
                        (int)swRebuildOnActivation_e.swDontRebuildActiveDoc,
                        ref activationErrors
                    ) as ModelDoc2;

                if (activatedAssembly == null)
                {
                    closeErrors.Add(
                        "فعال‌سازی اسمبلی اصلی ناموفق بود. کد خطا: " +
                        activationErrors +
                        "؛ برای جلوگیری از خطر، اسناد بسته نشدند."
                    );
                    return closeErrors;
                }
            }
            catch (Exception ex)
            {
                closeErrors.Add(
                    "فعال‌سازی اسمبلی اصلی ناموفق بود: " +
                    ex.Message +
                    "؛ اسناد بسته نشدند."
                );
                return closeErrors;
            }

            // ارجاع مستقیم به اسناد را نگه می‌داریم تا بعداً مجبور نباشیم
            // سند را فقط با عنوان آن دوباره جست‌وجو کنیم.
            List<ModelDoc2> documentsToClose =
                new List<ModelDoc2>();

            ModelDoc2 doc = swApp.GetFirstDocument() as ModelDoc2;

            while (doc != null)
            {
                ModelDoc2 nextDoc = doc.GetNext() as ModelDoc2;

                string currentPath = doc.GetPathName();
                string currentTitle = doc.GetTitle();

                bool isMainAssembly = false;

                if (!String.IsNullOrEmpty(mainAssemblyPath) &&
                    !String.IsNullOrEmpty(currentPath))
                {
                    isMainAssembly = String.Equals(
                        Path.GetFullPath(currentPath),
                        Path.GetFullPath(mainAssemblyPath),
                        StringComparison.OrdinalIgnoreCase
                    );
                }
                else
                {
                    isMainAssembly = String.Equals(
                        currentTitle,
                        mainAssemblyTitle,
                        StringComparison.OrdinalIgnoreCase
                    );
                }

                if (!isMainAssembly)
                    documentsToClose.Add(doc);

                doc = nextDoc;
            }

            foreach (ModelDoc2 document in documentsToClose)
            {
                if (document == null)
                    continue;

                string title = "";

                try
                {
                    title = document.GetTitle();

                    int saveErrors = 0;
                    int saveWarnings = 0;

                    bool saved = document.Save3(
                        (int)swSaveAsOptions_e.swSaveAsOptions_Silent,
                        ref saveErrors,
                        ref saveWarnings
                    );

                    if (!saved)
                    {
                        closeErrors.Add(
                            "ذخیره فایل ناموفق بود و فایل بسته نشد: " +
                            title +
                            " | کد خطا: " + saveErrors +
                            " | کد هشدار: " + saveWarnings
                        );
                        continue;
                    }

                    // پنجره سند را می‌بندیم.
                    // GetOpenDocumentByName برای بررسی بسته‌شدن پنجره مناسب نیست؛
                    // ممکن است مدل به دلیل ارجاع اسمبلی همچنان در حافظه باشد.
                    swApp.CloseDoc(title);
                }
                catch (Exception ex)
                {
                    closeErrors.Add(
                        "خطا هنگام ذخیره یا بستن فایل " +
                        title + ": " + ex.Message
                    );
                }
            }

            // اطمینان نهایی از باز ماندن اسمبلی اصلی
            ModelDoc2 assemblyCheck = null;

            if (!String.IsNullOrEmpty(mainAssemblyPath))
                assemblyCheck =
                    swApp.GetOpenDocumentByName(mainAssemblyPath) as ModelDoc2;

            if (assemblyCheck == null)
            {
                closeErrors.Add(
                    "هشدار مهم: اسمبلی اصلی پس از عملیات در فهرست اسناد باز پیدا نشد."
                );
            }

            return closeErrors;
        }

        private void ExportSelectedGroups(
            List<PartGroup> selectedGroups)
        {
            if (combinedWorkflowMode)
                combinedExportedDxfPaths = new List<string>();

            ModelDoc2 mainAssembly = swApp.ActiveDoc as ModelDoc2;

            if (mainAssembly == null ||
                mainAssembly.GetType() !=
                (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                string message = "اسمبلی اصلی شناسایی نشد. عملیات متوقف شد.";
                if (combinedWorkflowMode)
                    combinedExportErrors.Add(message);
                else
                    MessageBox.Show(message);
                return;
            }

            string desktop =
                System.Environment.GetFolderPath(
                    System.Environment.SpecialFolder.DesktopDirectory
                );

            string outputFolder =
                Path.Combine(
                    desktop,
                    "SRF",
                    "DXF_Parts"
                );

            try
            {
                Directory.CreateDirectory(outputFolder);
            }
            catch (Exception ex)
            {
                string message = "ساخت پوشه خروجی ناموفق بود: " + ex.Message;
                if (combinedWorkflowMode)
                    combinedExportErrors.Add(message);
                else
                    MessageBox.Show(message, "SRF - خطای پوشه");
                return;
            }

            int successCount = 0;
            int failCount = 0;
            int skippedCount = 0;
            int totalInstances = 0;

            List<string> errors = new List<string>();

            for (int i = 0; i < selectedGroups.Count; i++)
            {
                PartGroup group = selectedGroups[i];

                totalInstances += group.Components.Count;

                if (!group.IsSheetMetal)
                {
                    skippedCount++;
                    continue;
                }

                if (group.Model == null)
                {
                    failCount++;

                    errors.Add(
                        group.Title + ": مدل قطعه در دسترس نیست."
                    );

                    continue;
                }

                string baseName =
                    SafeFileName(
                        Path.GetFileNameWithoutExtension(group.Path)
                    );

                if (String.IsNullOrEmpty(baseName))
                    baseName = SafeFileName(group.Title);

                string configName =
                    SafeFileName(group.Configuration);

                if (!String.IsNullOrEmpty(configName))
                    baseName += "_" + configName;

                baseName += "_" + (i + 1).ToString("000");

                string outputPath =
                    Path.Combine(
                        outputFolder,
                        baseName + ".dxf"
                    );

                string error;

                try
                {
                    if (File.Exists(outputPath))
                        File.Delete(outputPath);
                }
                catch (Exception deleteEx)
                {
                    failCount++;
                    errors.Add(group.Title + ": حذف DXF قبلی ناموفق بود: " + deleteEx.Message);
                    continue;
                }

                bool result = ExportFlatPatternDXF(
                    group.Model,
                    outputPath,
                    group.Configuration,
                    out error
                );

                if (result)
                {
                    successCount++;
                    if (combinedWorkflowMode)
                        combinedExportedDxfPaths.Add(outputPath);
                }
                else
                {
                    failCount++;

                    errors.Add(
                        group.Title +
                        " | پیکربندی: " + group.Configuration +
                        "\nمسیر: " + outputPath +
                        "\nعلت: " + error
                    );
                }
            }

            // پس از پایان خروجی تمام قطعات،
            // اسناد دیگر ذخیره و بسته می‌شوند.
            List<string> closeErrors =
                SaveAndCloseOtherDocuments(mainAssembly);

            if (combinedWorkflowMode)
            {
                foreach (string item in errors)
                    combinedExportErrors.Add(item);
                foreach (string item in closeErrors)
                    combinedExportErrors.Add("خطای ذخیره/بستن سند: " + item);
            }

            string report =
                "گزارش خروجی DXF - SRF\n\n" +
                "گروه‌های انتخاب‌شده: " +
                selectedGroups.Count + "\n" +
                "تعداد کل نمونه‌ها: " +
                totalInstances + "\n" +
                "خروجی موفق: " + successCount + "\n" +
                "خروجی ناموفق: " + failCount + "\n" +
                "قطعات غیر ورق‌کاری ردشده: " +
                skippedCount + "\n\n" +
                "مسیر ذخیره فایل‌ها:\n" +
                outputFolder;

            if (errors.Count > 0)
            {
                report += "\n\nجزئیات خطاهای DXF:\n";

                foreach (string item in errors)
                {
                    report +=
                        "\n----------------------\n" +
                        item + "\n";
                }
            }

            if (closeErrors.Count > 0)
            {
                report += "\n\nخطاهای ذخیره و بستن اسناد:\n";

                foreach (string item in closeErrors)
                {
                    report +=
                        "\n----------------------\n" +
                        item + "\n";
                }
            }
            else
            {
                report +=
                    "\n\nاسناد دیگر ذخیره و بسته شدند." +
                    "\nاسمبلی اصلی باز باقی ماند.";
            }

            if (!combinedWorkflowMode)
            {
                MessageBox.Show(
                    report,
                    "SRF - گزارش خروجی DXF",
                    MessageBoxButtons.OK,
                    failCount > 0 || closeErrors.Count > 0
                        ? MessageBoxIcon.Warning
                        : MessageBoxIcon.Information
                );
            }
        }
        // ---------------- SRF NESTING MODULE ----------------

        private const double NestingGap = 4.0;
        private const double NestingEdge = 4.0;
        private const double NestingEpsilon = 0.000001;

        private class DxfPair
        {
            public int Code;
            public string Value;

            public DxfPair(int code, string value)
            {
                Code = code;
                Value = value;
            }
        }

        private class DxfEntity
        {
            public string Type;
            public List<DxfPair> Pairs;

            public DxfEntity()
            {
                Pairs = new List<DxfPair>();
            }
        }

        private class NestPart
        {
            public string Name;
            public string SourcePath;
            public double Thickness;
            public int Quantity;
            public List<DxfEntity> Entities;
            public double MinX;
            public double MinY;
            public double MaxX;
            public double MaxY;
            public double Width;
            public double Height;
        }

        private class NestItem
        {
            public int Id;
            public NestPart Part;
            public int InstanceNumber;
        }

        private class NestRect
        {
            public double X;
            public double Y;
            public double Width;
            public double Height;

            public NestRect(double x, double y, double width, double height)
            {
                X = x;
                Y = y;
                Width = width;
                Height = height;
            }
        }

        private class NestPlacement
        {
            public NestItem Item;
            public double X;
            public double Y;
            public bool Rotated90;
        }

        private class NestLayout
        {
            public double SheetWidth;
            public double SheetHeight;
            public List<NestPlacement> Placements;
            public double UsedPartArea;

            public NestLayout()
            {
                Placements = new List<NestPlacement>();
                UsedPartArea = 0;
            }
        }

        public void SRF_NestingButton()
        {
            List<PartGroup> assemblyGroups = new List<PartGroup>();
            ModelDoc2 activeModel = swApp.ActiveDoc as ModelDoc2;

            if (activeModel != null &&
                activeModel.GetType() == (int)swDocumentTypes_e.swDocASSEMBLY)
            {
                AssemblyDoc assembly = activeModel as AssemblyDoc;
                if (assembly != null)
                    assemblyGroups = GetAssemblyGroups(assembly);
            }

            string desktop = System.Environment.GetFolderPath(
                System.Environment.SpecialFolder.DesktopDirectory
            );
            string inputFolder = Path.Combine(desktop, "SRF", "DXF_Parts");

            if (!Directory.Exists(inputFolder))
            {
                MessageBox.Show(
                    "پوشه DXFهای اولیه پیدا نشد:\n" + inputFolder +
                    "\nابتدا با دکمه خروجی DXF قطعات را بسازید.",
                    "SRF - انتخاب فایل‌های چیدمان"
                );
                return;
            }

            string[] selectedFiles;
            using (System.Windows.Forms.OpenFileDialog dialog = new System.Windows.Forms.OpenFileDialog())
            {
                dialog.Title = "انتخاب DXFهای قطعات برای چیدمان";
                dialog.InitialDirectory = inputFolder;
                dialog.Filter = "فایل‌های DXF (*.dxf)|*.dxf";
                dialog.Multiselect = true;
                dialog.CheckFileExists = true;
                dialog.CheckPathExists = true;
                dialog.RestoreDirectory = true;

                if (dialog.ShowDialog() != DialogResult.OK)
                    return;

                selectedFiles = dialog.FileNames;
            }

            StartNestingWithFiles(selectedFiles, assemblyGroups, new List<string>());
        }

        private void StartNestingWithFiles(
            string[] selectedFiles,
            List<PartGroup> assemblyGroups,
            List<string> initialErrors)
        {
            if (selectedFiles == null || selectedFiles.Length == 0)
            {
                MessageBox.Show("هیچ فایل DXF برای چیدمان دریافت نشد.", "SRF - چیدمان ورق");
                return;
            }

            List<NestPart> selectedParts = new List<NestPart>();
            List<string> inputErrors = initialErrors == null
                ? new List<string>()
                : new List<string>(initialErrors);

            foreach (string filePath in selectedFiles)
            {
                string readError;
                NestPart part = ReadNestingDxf(filePath, out readError);

                if (part == null)
                {
                    inputErrors.Add(
                        Path.GetFileName(filePath) + " | خطای خواندن DXF: " + readError
                    );
                    continue;
                }

                part.Name = Path.GetFileNameWithoutExtension(filePath);
                part.SourcePath = filePath;
                part.Quantity = 1;
                part.Thickness = 0.0;

                PartGroup matchedGroup = FindMatchingAssemblyGroup(
                    filePath,
                    assemblyGroups
                );

                if (matchedGroup != null)
                {
                    part.Thickness = Math.Round(matchedGroup.Thickness, 3);
                    part.Quantity = matchedGroup.Components.Count;
                    part.Name = matchedGroup.Title;
                }

                selectedParts.Add(part);
            }

            if (selectedParts.Count == 0)
            {
                string detail = "هیچ فایل DXF قابل استفاده‌ای انتخاب یا خوانده نشد.";
                if (inputErrors.Count > 0)
                {
                    detail += "\n\n";
                    foreach (string item in inputErrors)
                        detail += "- " + item + "\n";
                }

                MessageBox.Show(detail, "SRF - چیدمان ورق");
                return;
            }

            if (!ConfigureProductionBatchMultiplier(selectedParts))
                return;

            if (!ConfigureNestingPartRows(selectedParts))
                return;

            int sheetMode = 0;

            using (Form form = new Form())
            {
                form.Text = "SRF - انتخاب ابعاد ورق خام";
                form.Width = 450;
                form.Height = 300;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.MinimizeBox = false;

                Label info = new Label();
                info.Left = 18;
                info.Top = 15;
                info.Width = 400;
                info.Height = 38;
                info.Text = "ابعاد ورق خام مورد استفاده را انتخاب کنید:";

                RadioButton largeOnly = new RadioButton();
                largeOnly.Left = 25;
                largeOnly.Top = 62;
                largeOnly.Width = 390;
                largeOnly.Text = "فقط ورق بزرگ  (1250 × 2500 mm)";
                largeOnly.Checked = true;

                RadioButton smallOnly = new RadioButton();
                smallOnly.Left = 25;
                smallOnly.Top = 98;
                smallOnly.Width = 390;
                smallOnly.Text = "فقط ورق کوچک  (1000 × 2000 mm)";

                RadioButton bothSizes = new RadioButton();
                bothSizes.Left = 25;
                bothSizes.Top = 134;
                bothSizes.Width = 390;
                bothSizes.Text = "هر دو اندازه؛ انتخاب خودکار ورق مناسب";

                Label spacing = new Label();
                spacing.Left = 25;
                spacing.Top = 176;
                spacing.Width = 390;
                spacing.Height = 34;
                spacing.Text = "فاصله قطعات و فاصله از لبه ورق: 4 mm\nچرخش: 0 یا 90 درجه؛ بدون قرینه‌سازی؛ بدون محدودیت تعداد قطعه در هر ورق";

                Button start = new Button();
                start.Left = 205;
                start.Top = 220;
                start.Width = 105;
                start.Text = "شروع چیدمان";
                start.DialogResult = DialogResult.OK;

                Button cancel = new Button();
                cancel.Left = 320;
                cancel.Top = 220;
                cancel.Width = 90;
                cancel.Text = "انصراف";
                cancel.DialogResult = DialogResult.Cancel;

                form.Controls.Add(info);
                form.Controls.Add(largeOnly);
                form.Controls.Add(smallOnly);
                form.Controls.Add(bothSizes);
                form.Controls.Add(spacing);
                form.Controls.Add(start);
                form.Controls.Add(cancel);
                form.AcceptButton = start;
                form.CancelButton = cancel;

                if (form.ShowDialog() != DialogResult.OK)
                    return;

                if (smallOnly.Checked)
                    sheetMode = 1;
                else if (bothSizes.Checked)
                    sheetMode = 2;
                else
                    sheetMode = 0;
            }

            RunNesting(selectedParts, sheetMode, inputErrors);
        }

        private PartGroup FindMatchingAssemblyGroup(
            string dxfPath,
            List<PartGroup> groups)
        {
            if (groups == null || String.IsNullOrEmpty(dxfPath))
                return null;

            string fileName = Path.GetFileNameWithoutExtension(dxfPath);
            PartGroup bestMatch = null;
            int bestPrefixLength = -1;
            bool ambiguous = false;

            foreach (PartGroup group in groups)
            {
                if (group == null || !group.IsSheetMetal ||
                    String.IsNullOrEmpty(group.Path) ||
                    group.Components == null || group.Components.Count == 0)
                    continue;

                string partName = SafeFileName(
                    Path.GetFileNameWithoutExtension(group.Path)
                );
                string configName = SafeFileName(group.Configuration);

                string prefix = partName + "_";
                if (!String.IsNullOrEmpty(configName))
                    prefix = partName + "_" + configName + "_";

                if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                string suffix = fileName.Substring(prefix.Length);
                bool numericSuffix = suffix.Length > 0;
                for (int i = 0; i < suffix.Length; i++)
                {
                    if (!Char.IsDigit(suffix[i]))
                    {
                        numericSuffix = false;
                        break;
                    }
                }

                if (!numericSuffix)
                    continue;

                if (prefix.Length > bestPrefixLength)
                {
                    bestMatch = group;
                    bestPrefixLength = prefix.Length;
                    ambiguous = false;
                }
                else if (prefix.Length == bestPrefixLength)
                {
                    ambiguous = true;
                }
            }

            return ambiguous ? null : bestMatch;
        }

        // Ask how many production sets will be nested. Assembly-derived or
        // file-derived per-set counts are multiplied once and previewed before editing.
        private bool ConfigureProductionBatchMultiplier(List<NestPart> parts)
        {
            if (parts == null || parts.Count == 0)
                return false;

            using (Form form = new Form())
            {
                form.Text = "SRF - تعداد سری تولید قبل از چیدمان";
                form.Width = 790;
                form.Height = 500;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.FixedDialog;
                form.MaximizeBox = false;
                form.MinimizeBox = false;

                Label info = new Label();
                info.Left = 14;
                info.Top = 12;
                info.Width = 745;
                info.Height = 42;
                info.Text = "تعداد سری/دستگاه موردنیاز را وارد کنید. تعداد نهایی هر قطعه برابر است با تعداد فعلی ضربدر ضریب تولید. مثال: ضریب ۲، تعداد فعلی ۴ را به ۸ تبدیل می‌کند.";

                Label multiplierLabel = new Label();
                multiplierLabel.Left = 16;
                multiplierLabel.Top = 65;
                multiplierLabel.Width = 155;
                multiplierLabel.Text = "ضریب تعداد تولید:";

                NumericUpDown multiplierInput = new NumericUpDown();
                multiplierInput.Left = 175;
                multiplierInput.Top = 61;
                multiplierInput.Width = 110;
                multiplierInput.Minimum = 1;
                multiplierInput.Maximum = 100000;
                multiplierInput.Value = 1;
                multiplierInput.DecimalPlaces = 0;
                multiplierInput.ThousandsSeparator = true;

                Label previewLabel = new Label();
                previewLabel.Left = 310;
                previewLabel.Top = 65;
                previewLabel.Width = 445;
                previewLabel.Text = "پیش‌نمایش تعداد نهایی قطعات:";

                DataGridView grid = new DataGridView();
                grid.Left = 14;
                grid.Top = 100;
                grid.Width = 745;
                grid.Height = 300;
                grid.AllowUserToAddRows = false;
                grid.AllowUserToDeleteRows = false;
                grid.ReadOnly = true;
                grid.RowHeadersVisible = false;
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
                grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
                grid.Columns.Add("PartName", "قطعه / فایل");
                grid.Columns.Add("CurrentCount", "تعداد فعلی");
                grid.Columns.Add("PlannedCount", "تعداد پس از ضریب");
                grid.Columns[0].FillWeight = 58;
                grid.Columns[1].FillWeight = 18;
                grid.Columns[2].FillWeight = 24;

                for (int i = 0; i < parts.Count; i++)
                {
                    int current = parts[i].Quantity < 1 ? 1 : parts[i].Quantity;
                    grid.Rows.Add(parts[i].Name,
                        current.ToString(CultureInfo.InvariantCulture),
                        current.ToString(CultureInfo.InvariantCulture));
                }

                Action refreshPreview = delegate
                {
                    int multiplier = (int)multiplierInput.Value;
                    for (int i = 0; i < parts.Count; i++)
                    {
                        long current = parts[i].Quantity < 1 ? 1L : (long)parts[i].Quantity;
                        long planned = current * (long)multiplier;
                        grid.Rows[i].Cells[2].Value = planned > Int32.MaxValue
                            ? "بیش از حد مجاز"
                            : planned.ToString(CultureInfo.InvariantCulture);
                    }
                };

                multiplierInput.ValueChanged += delegate
                {
                    refreshPreview();
                };

                Button confirm = new Button();
                confirm.Left = 520;
                confirm.Top = 415;
                confirm.Width = 115;
                confirm.Text = "تأیید و ادامه";

                Button cancel = new Button();
                cancel.Left = 645;
                cancel.Top = 415;
                cancel.Width = 115;
                cancel.Text = "انصراف";
                cancel.DialogResult = DialogResult.Cancel;

                confirm.Click += delegate
                {
                    int multiplier = (int)multiplierInput.Value;
                    for (int i = 0; i < parts.Count; i++)
                    {
                        int current = parts[i].Quantity < 1 ? 1 : parts[i].Quantity;
                        if (current > Int32.MaxValue / multiplier)
                        {
                            MessageBox.Show(
                                "تعداد نهایی قطعه «" + parts[i].Name +
                                "» از ظرفیت عددی مجاز بیشتر می‌شود. ضریب تولید را کاهش دهید.",
                                "SRF - تعداد تولید",
                                MessageBoxButtons.OK,
                                MessageBoxIcon.Warning
                            );
                            return;
                        }
                    }

                    for (int i = 0; i < parts.Count; i++)
                    {
                        int current = parts[i].Quantity < 1 ? 1 : parts[i].Quantity;
                        parts[i].Quantity = current * multiplier;
                    }

                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };

                form.Controls.Add(info);
                form.Controls.Add(multiplierLabel);
                form.Controls.Add(multiplierInput);
                form.Controls.Add(previewLabel);
                form.Controls.Add(grid);
                form.Controls.Add(confirm);
                form.Controls.Add(cancel);
                form.AcceptButton = confirm;
                form.CancelButton = cancel;

                refreshPreview();
                return form.ShowDialog() == DialogResult.OK;
            }
        }

        private bool ConfigureNestingPartRows(List<NestPart> parts)
        {
            using (Form form = new Form())
            {
                form.Text = "SRF - تعداد و ضخامت قطعات انتخاب‌شده";
                form.Width = 850;
                form.Height = 500;
                form.StartPosition = FormStartPosition.CenterScreen;
                form.FormBorderStyle = FormBorderStyle.Sizable;
                form.MinimizeBox = false;

                Label info = new Label();
                info.Left = 12;
                info.Top = 12;
                info.Width = 805;
                info.Height = 42;
                info.Text = "ضخامت و تعداد فعلی از فایل‌ها و اسمبلی خوانده شده و ضریب تولید روی تعدادها اعمال شده است؛ " +
                    "تعداد نهایی پیشنهادی را در این جدول می‌توانید اصلاح کنید.";

                DataGridView grid = new DataGridView();
                grid.Left = 12;
                grid.Top = 62;
                grid.Width = 805;
                grid.Height = 330;
                grid.AllowUserToAddRows = false;
                grid.AllowUserToDeleteRows = false;
                grid.RowHeadersVisible = false;
                grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
                grid.SelectionMode = DataGridViewSelectionMode.CellSelect;
                grid.MultiSelect = false;
                grid.Columns.Add("FileName", "فایل / قطعه");
                grid.Columns.Add("Thickness", "ضخامت (mm)");
                grid.Columns.Add("Quantity", "تعداد نمونه");
                grid.Columns[0].ReadOnly = true;
                grid.Columns[0].FillWeight = 64;
                grid.Columns[1].FillWeight = 18;
                grid.Columns[2].FillWeight = 18;

                foreach (NestPart part in parts)
                {
                    string thicknessText = part.Thickness > 0.0001
                        ? FormatDxfNumber(part.Thickness)
                        : "";
                    string quantityText = part.Quantity > 0
                        ? part.Quantity.ToString(CultureInfo.InvariantCulture)
                        : "1";

                    grid.Rows.Add(part.Name, thicknessText, quantityText);
                }

                Button start = new Button();
                start.Left = 590;
                start.Top = 410;
                start.Width = 105;
                start.Text = "تأیید";

                Button cancel = new Button();
                cancel.Left = 710;
                cancel.Top = 410;
                cancel.Width = 105;
                cancel.Text = "انصراف";
                cancel.DialogResult = DialogResult.Cancel;

                start.Click += delegate
                {
                    grid.EndEdit();

                    for (int i = 0; i < parts.Count; i++)
                    {
                        string thicknessText = Convert.ToString(
                            grid.Rows[i].Cells[1].Value
                        );
                        string quantityText = Convert.ToString(
                            grid.Rows[i].Cells[2].Value
                        );

                        double thickness;
                        int quantity;

                        if (!TryParseNestingDouble(thicknessText, out thickness) ||
                            thickness <= 0.0001)
                        {
                            MessageBox.Show(
                                "ضخامت ردیف " + (i + 1).ToString() +
                                " معتبر نیست. ضخامت را بر حسب میلی‌متر وارد کنید.",
                                "SRF - بررسی اطلاعات"
                            );
                            return;
                        }

                        if (!Int32.TryParse(
                            quantityText,
                            NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out quantity
                        ) || quantity < 1)
                        {
                            MessageBox.Show(
                                "تعداد ردیف " + (i + 1).ToString() +
                                " معتبر نیست. تعداد باید عدد صحیح بزرگ‌تر از صفر باشد.",
                                "SRF - بررسی اطلاعات"
                            );
                            return;
                        }

                        parts[i].Thickness = Math.Round(thickness, 3);
                        parts[i].Quantity = quantity;
                    }

                    form.DialogResult = DialogResult.OK;
                    form.Close();
                };

                form.Controls.Add(info);
                form.Controls.Add(grid);
                form.Controls.Add(start);
                form.Controls.Add(cancel);
                form.AcceptButton = start;
                form.CancelButton = cancel;

                return form.ShowDialog() == DialogResult.OK;
            }
        }

        private bool TryParseNestingDouble(string text, out double value)
        {
            value = 0.0;
            if (String.IsNullOrEmpty(text))
                return false;

            char[] chars = text.Trim().Replace(',', '.').ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (chars[i] >= '\u06F0' && chars[i] <= '\u06F9')
                    chars[i] = (char)('0' + chars[i] - '\u06F0');
                else if (chars[i] >= '\u0660' && chars[i] <= '\u0669')
                    chars[i] = (char)('0' + chars[i] - '\u0660');
            }

            if (!Double.TryParse(
                new string(chars),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value
            ))
                return false;

            return !Double.IsNaN(value) && !Double.IsInfinity(value);
        }

        private void RunNesting(
            List<NestPart> sourceParts,
            int sheetMode,
            List<string> inputErrors)
        {
            string desktop = System.Environment.GetFolderPath(
                System.Environment.SpecialFolder.DesktopDirectory
            );

            string outputRoot = Path.Combine(desktop, "SRF", "Nesting_DXF");
            string runName = "Nesting_" + DateTime.Now.ToString(
                "yyyyMMdd_HHmmss_fff",
                CultureInfo.InvariantCulture
            );
            string outputFolder = Path.Combine(outputRoot, runName);

            try
            {
                Directory.CreateDirectory(outputFolder);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "ساخت پوشه چیدمان ناموفق بود:\n" + ex.Message,
                    "SRF - چیدمان ورق"
                );
                return;
            }

            int rejectedInputFiles = inputErrors == null ? 0 : inputErrors.Count;
            int selectedFileCount = (sourceParts == null ? 0 : sourceParts.Count) +
                rejectedInputFiles;
            List<string> errors = inputErrors == null
                ? new List<string>()
                : new List<string>(inputErrors);
            SortedDictionary<double, List<NestPart>> thicknessGroups =
                new SortedDictionary<double, List<NestPart>>();

            int inputPartGroups = 0;
            int totalInstances = 0;
            int sheetCount = 0;
            int placedInstances = 0;

            try
            {
                foreach (NestPart part in sourceParts)
                {
                    if (part == null || part.Entities == null || part.Entities.Count == 0)
                        continue;

                    if (part.Thickness <= 0.0001 || part.Quantity < 1)
                    {
                        errors.Add(
                            (part.Name ?? "قطعه") +
                            ": ضخامت یا تعداد معتبر نیست؛ این فایل وارد چیدمان نشد."
                        );
                        continue;
                    }

                    part.Thickness = Math.Round(part.Thickness, 3);
                    List<NestPart> bucket;
                    if (!thicknessGroups.TryGetValue(part.Thickness, out bucket))
                    {
                        bucket = new List<NestPart>();
                        thicknessGroups.Add(part.Thickness, bucket);
                    }

                    bucket.Add(part);
                    inputPartGroups++;
                    totalInstances += part.Quantity;
                }

                foreach (KeyValuePair<double, List<NestPart>> thicknessEntry in thicknessGroups)
                {
                    double thickness = thicknessEntry.Key;
                    List<NestItem> remaining = new List<NestItem>();
                    int nextId = 1;

                    foreach (NestPart part in thicknessEntry.Value)
                    {
                        for (int instance = 1; instance <= part.Quantity; instance++)
                        {
                            NestItem item = new NestItem();
                            item.Id = nextId++;
                            item.Part = part;
                            item.InstanceNumber = instance;
                            remaining.Add(item);
                        }
                    }

                    int sheetIndexForThickness = 1;

                    while (remaining.Count > 0)
                    {
                        NestLayout layout = ChooseNestingLayout(remaining, sheetMode);

                        if (layout == null || layout.Placements.Count == 0)
                        {
                            errors.Add(
                                "ضخامت " + thickness.ToString("0.###", CultureInfo.InvariantCulture) +
                                " mm: تعداد " + remaining.Count.ToString(CultureInfo.InvariantCulture) +
                                " نمونه در ابعاد ورق انتخاب‌شده جا نشد."
                            );
                            break;
                        }

                        string thicknessText = thickness.ToString(
                            "0.###", CultureInfo.InvariantCulture
                        ).Replace('.', '_');
                        string fileName = "THK_" + thicknessText + "mm_" +
                            ((int)layout.SheetWidth).ToString(CultureInfo.InvariantCulture) + "x" +
                            ((int)layout.SheetHeight).ToString(CultureInfo.InvariantCulture) + "_" +
                            sheetIndexForThickness.ToString("000", CultureInfo.InvariantCulture) + ".dxf";

                        string outPath = Path.Combine(outputFolder, fileName);
                        string writeError;

                        if (!WriteNestingDxf(outPath, layout, out writeError))
                        {
                            errors.Add(fileName + ": " + writeError);
                            break;
                        }

                        HashSet<int> placedIds = new HashSet<int>();
                        foreach (NestPlacement placement in layout.Placements)
                        {
                            placedIds.Add(placement.Item.Id);
                            placedInstances++;
                        }

                        int previousRemainingCount = remaining.Count;
                        remaining.RemoveAll(delegate(NestItem item)
                        {
                            return placedIds.Contains(item.Id);
                        });

                        if (remaining.Count >= previousRemainingCount)
                        {
                            errors.Add(
                                fileName + ": عملیات متوقف شد؛ هیچ قطعه‌ای از فهرست باقی‌مانده حذف نشد."
                            );
                            break;
                        }

                        sheetCount++;
                        sheetIndexForThickness++;
                    }
                }

                int notPlacedInstances = totalInstances - placedInstances;

                string report =
                    "گزارش چیدمان ورق - SRF\n\n" +
                    "تعداد کل فایل‌های انتخاب‌شده: " + selectedFileCount + "\n" +
                    "فایل‌های خوانده‌شده و قابل استفاده: " + inputPartGroups + "\n" +
                    "موارد نیازمند بررسی پیش از چیدمان: " + rejectedInputFiles + "\n" +
                    "تعداد نمونه‌های واقعی از فایل‌های قابل استفاده: " + totalInstances + "\n" +
                    "تعداد ورق‌های چیده‌شده: " + sheetCount + "\n" +
                    "تعداد قطعات جانمایی‌شده: " + placedInstances + "\n" +
                    "تعداد قطعات جانمایی‌نشده: " + notPlacedInstances + "\n" +
                    "تعداد قطعات هر ورق: بر اساس فضای قابل استفاده و بدون سقف ثابت\n" +
                    "فاصله بین قطعات: 4 mm\n" +
                    "فاصله از لبه ورق: 4 mm\n\n" +
                    "مسیر فایل‌های چیدمان:\n" + outputFolder;

                if (errors.Count > 0)
                {
                    report += "\n\nموارد نیازمند بررسی:\n";
                    foreach (string item in errors)
                        report += "\n- " + item;
                }

                MessageBox.Show(
                    report,
                    "SRF - گزارش چیدمان",
                    MessageBoxButtons.OK,
                    errors.Count > 0 || notPlacedInstances > 0
                        ? MessageBoxIcon.Warning
                        : MessageBoxIcon.Information
                );
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "خطای غیرمنتظره در چیدمان:\n" + ex.ToString(),
                    "SRF - خطای چیدمان"
                );
            }
        }

        private struct NestVector3
        {
            public double X;
            public double Y;
            public double Z;
            public NestVector3(double x, double y, double z) { X = x; Y = y; Z = z; }
        }

        private double NestDot(NestVector3 a, NestVector3 b)
        {
            return a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        }

        private NestVector3 NestCross(NestVector3 a, NestVector3 b)
        {
            return new NestVector3(a.Y * b.Z - a.Z * b.Y,
                a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }

        private NestVector3 NestNormalize(NestVector3 v)
        {
            double length = Math.Sqrt(NestDot(v, v));
            if (length < 0.0000000001) throw new InvalidDataException("بردار نرمال DXF نامعتبر است.");
            return new NestVector3(v.X / length, v.Y / length, v.Z / length);
        }

        private bool IsNestingOcsEntity(string type)
        {
            return type == "ARC" || type == "CIRCLE" || type == "LWPOLYLINE" || type == "POLYLINE";
        }

        private NestVector3 GetEntityExtrusionNormal(DxfEntity entity)
        {
            double nx, ny, nz;
            if (!TryGetEntityNumber(entity, 210, 0, out nx)) nx = 0.0;
            if (!TryGetEntityNumber(entity, 220, 0, out ny)) ny = 0.0;
            if (!TryGetEntityNumber(entity, 230, 0, out nz)) nz = 1.0;
            return NestNormalize(new NestVector3(nx, ny, nz));
        }

        private void GetNestingOcsAxes(NestVector3 normal,
            out NestVector3 axisX, out NestVector3 axisY)
        {
            NestVector3 worldY = new NestVector3(0, 1, 0);
            NestVector3 worldZ = new NestVector3(0, 0, 1);
            if (Math.Abs(normal.X) < (1.0 / 64.0) &&
                Math.Abs(normal.Y) < (1.0 / 64.0))
                axisX = NestNormalize(NestCross(worldY, normal));
            else
                axisX = NestNormalize(NestCross(worldZ, normal));
            axisY = NestNormalize(NestCross(normal, axisX));
        }

        private NestVector3 ProjectOcsPointToLocal(double x, double y, double elevation,
            NestVector3 entityNormal, NestVector3 axisX, NestVector3 axisY,
            NestVector3 commonNormal, double planeOffset)
        {
            NestVector3 entityAxisX, entityAxisY;
            GetNestingOcsAxes(entityNormal, out entityAxisX, out entityAxisY);

            NestVector3 point = new NestVector3(
                entityAxisX.X * x + entityAxisY.X * y + entityNormal.X * elevation,
                entityAxisX.Y * x + entityAxisY.Y * y + entityNormal.Y * elevation,
                entityAxisX.Z * x + entityAxisY.Z * y + entityNormal.Z * elevation);

            if (Math.Abs(NestDot(point, commonNormal) - planeOffset) > 0.05)
                throw new InvalidDataException(
                    "یک موجودیت OCS خارج از صفحه مشترک هندسه قرار دارد.");

            return new NestVector3(NestDot(point, axisX), NestDot(point, axisY), 0.0);
        }

        private void ProjectOcsCoordinatePairs(DxfEntity entity,
            int xCode, int yCode, double elevation, NestVector3 entityNormal,
            NestVector3 axisX, NestVector3 axisY, NestVector3 commonNormal,
            double planeOffset)
        {
            List<int> xIndexes = new List<int>();
            List<int> yIndexes = new List<int>();
            for (int i = 0; i < entity.Pairs.Count; i++)
            {
                if (entity.Pairs[i].Code == xCode) xIndexes.Add(i);
                else if (entity.Pairs[i].Code == yCode) yIndexes.Add(i);
            }

            if (xIndexes.Count != yIndexes.Count || xIndexes.Count == 0)
                throw new InvalidDataException(
                    "تعداد مختصات X/Y در موجودیت OCS ناسازگار است.");

            for (int i = 0; i < xIndexes.Count; i++)
            {
                double x, y;
                if (!Double.TryParse(entity.Pairs[xIndexes[i]].Value,
                        NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                    !Double.TryParse(entity.Pairs[yIndexes[i]].Value,
                        NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                    throw new InvalidDataException("مختصات OCS نامعتبر است.");

                NestVector3 projected = ProjectOcsPointToLocal(x, y, elevation,
                    entityNormal, axisX, axisY, commonNormal, planeOffset);
                entity.Pairs[xIndexes[i]].Value = FormatDxfNumber(projected.X);
                entity.Pairs[yIndexes[i]].Value = FormatDxfNumber(projected.Y);
            }
        }

        private double MapOcsAngleToLocal(double angleDegrees,
            NestVector3 entityNormal, NestVector3 axisX, NestVector3 axisY)
        {
            NestVector3 entityAxisX, entityAxisY;
            GetNestingOcsAxes(entityNormal, out entityAxisX, out entityAxisY);
            double radians = angleDegrees * Math.PI / 180.0;
            double c = Math.Cos(radians);
            double sn = Math.Sin(radians);
            NestVector3 direction = new NestVector3(
                entityAxisX.X * c + entityAxisY.X * sn,
                entityAxisX.Y * c + entityAxisY.Y * sn,
                entityAxisX.Z * c + entityAxisY.Z * sn);
            double x = NestDot(direction, axisX);
            double y = NestDot(direction, axisY);
            return NormalizeAngle360(Math.Atan2(y, x) * 180.0 / Math.PI);
        }

        private void InvertPolylineBulges(DxfEntity entity)
        {
            foreach (DxfPair pair in entity.Pairs)
            {
                if (pair.Code != 42) continue;
                double bulge;
                if (Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out bulge))
                    pair.Value = FormatDxfNumber(-bulge);
            }
        }

        private bool NormalizeNestingEntities(List<DxfEntity> source,
            out List<DxfEntity> result, out string error)
        {
            result = new List<DxfEntity>();
            error = "";
            try
            {
                NestVector3 normal = new NestVector3(0, 0, 1);
                bool gotNormal = false;

                // Prefer a normal stored by an OCS entity. The direction
                // derived from LINE endpoint order is arbitrary and must not
                // be used to reject otherwise coplanar OCS geometry.
                foreach (DxfEntity e in source)
                {
                    if (!IsNestingOcsEntity(e.Type)) continue;
                    normal = GetEntityExtrusionNormal(e);
                    gotNormal = true;
                    break;
                }

                // SPLINE control points are WCS coordinates, but its extrusion
                // normal is still a reliable plane normal when no OCS entity exists.
                if (!gotNormal)
                {
                    foreach (DxfEntity e in source)
                    {
                        if (e.Type != "SPLINE") continue;
                        normal = GetEntityExtrusionNormal(e);
                        gotNormal = true;
                        break;
                    }
                }

                // LINE-only DXFs have no extrusion normal. Infer the plane from
                // non-collinear WCS endpoints; the sign is arbitrary but harmless
                // because no OCS coordinates need to be interpreted in that case.
                if (!gotNormal)
                {
                    List<NestVector3> linePoints = new List<NestVector3>();
                    foreach (DxfEntity lineEntity in source)
                    {
                        if (lineEntity.Type != "LINE") continue;
                        double x1, y1, z1, x2, y2, z2;
                        if (TryGetEntityNumber(lineEntity, 10, 0, out x1) &&
                            TryGetEntityNumber(lineEntity, 20, 0, out y1) &&
                            TryGetEntityNumber(lineEntity, 11, 0, out x2) &&
                            TryGetEntityNumber(lineEntity, 21, 0, out y2))
                        {
                            if (!TryGetEntityNumber(lineEntity, 30, 0, out z1)) z1 = 0.0;
                            if (!TryGetEntityNumber(lineEntity, 31, 0, out z2)) z2 = 0.0;
                            linePoints.Add(new NestVector3(x1, y1, z1));
                            linePoints.Add(new NestVector3(x2, y2, z2));
                        }
                    }
                    if (linePoints.Count >= 3)
                    {
                        NestVector3 origin = linePoints[0];
                        bool inferred = false;
                        for (int pi = 1; pi < linePoints.Count - 1 && !inferred; pi++)
                        {
                            NestVector3 v1 = new NestVector3(linePoints[pi].X - origin.X,
                                linePoints[pi].Y - origin.Y, linePoints[pi].Z - origin.Z);
                            for (int pj = pi + 1; pj < linePoints.Count; pj++)
                            {
                                NestVector3 v2 = new NestVector3(linePoints[pj].X - origin.X,
                                    linePoints[pj].Y - origin.Y, linePoints[pj].Z - origin.Z);
                                NestVector3 cross = NestCross(v1, v2);
                                if (Math.Sqrt(NestDot(cross, cross)) > 1e-8)
                                {
                                    normal = NestNormalize(cross);
                                    gotNormal = true;
                                    inferred = true;
                                    break;
                                }
                            }
                        }
                    }
                }

                // Normals +N and -N describe the same physical plane. Accept
                // either sign and transform each OCS entity from its own basis
                // into the common local XY basis below. Only non-parallel normals
                // indicate genuinely different planes.
                foreach (DxfEntity e in source)
                {
                    if (!IsNestingOcsEntity(e.Type) && e.Type != "SPLINE") continue;
                    NestVector3 entityNormal = GetEntityExtrusionNormal(e);
                    if (Math.Abs(NestDot(normal, entityNormal)) < 0.999999)
                    {
                        error = "قطعه دارای موجودیت‌هایی با صفحه‌های هندسی متفاوت است؛ چیدمان دوبعدی امن نیست.";
                        return false;
                    }
                }

                NestVector3 axisX, axisY;
                GetNestingOcsAxes(normal, out axisX, out axisY);

                // Find the signed offset of the common plane. OCS elevation is
                // measured along each entity's own normal, so account for a
                // reversed normal when converting the elevation to the common sign.
                double planeOffset = 0.0;
                bool gotPlaneOffset = false;
                foreach (DxfEntity e in source)
                {
                    if (IsNestingOcsEntity(e.Type))
                    {
                        int zCode = e.Type == "LWPOLYLINE" ? 38 : 30;
                        double elevation;
                        if (!TryGetEntityNumber(e, zCode, 0, out elevation)) elevation = 0.0;
                        NestVector3 entityNormal = GetEntityExtrusionNormal(e);
                        planeOffset = NestDot(entityNormal, normal) * elevation;
                        gotPlaneOffset = true;
                        break;
                    }
                }
                if (!gotPlaneOffset)
                {
                    foreach (DxfEntity e in source)
                    {
                        if (e.Type == "LINE" || e.Type == "POINT" ||
                            e.Type == "SOLID" || e.Type == "TRACE" ||
                            e.Type == "3DFACE" || e.Type == "SPLINE")
                        {
                            double px, py, pz;
                            if (TryGetEntityNumber(e, 10, 0, out px) &&
                                TryGetEntityNumber(e, 20, 0, out py))
                            {
                                if (!TryGetEntityNumber(e, 30, 0, out pz)) pz = 0.0;
                                planeOffset = NestDot(new NestVector3(px, py, pz), normal);
                                gotPlaneOffset = true;
                                break;
                            }
                        }
                    }
                }
                if (!gotPlaneOffset) planeOffset = 0.0;

                bool insidePolyline = false;
                NestVector3 polylineNormal = new NestVector3(0, 0, 1);
                double polylineElevation = 0.0;
                double polylineOrientation = 1.0;

                foreach (DxfEntity e in source)
                {
                    if (e.Type == "SPLINE")
                    {
                        List<DxfEntity> splineLines;
                        string splineError;
                        if (!FlattenDxfSpline(e, axisX, axisY, normal, planeOffset,
                            out splineLines, out splineError))
                        {
                            error = splineError;
                            return false;
                        }
                        result.AddRange(splineLines);
                        continue;
                    }

                    DxfEntity copy = new DxfEntity();
                    copy.Type = e.Type;
                    foreach (DxfPair pair in e.Pairs)
                    {
                        if (pair.Code == 210 || pair.Code == 220 || pair.Code == 230) continue;
                        copy.Pairs.Add(new DxfPair(pair.Code, pair.Value));
                    }

                    if (e.Type == "LINE" || e.Type == "POINT" || e.Type == "SOLID" ||
                        e.Type == "TRACE" || e.Type == "3DFACE")
                    {
                        for (int baseCode = 10; baseCode <= 13; baseCode++)
                            ProjectWcsPoint(copy, baseCode, baseCode + 10, baseCode + 20,
                                axisX, axisY, normal, planeOffset);
                    }
                    else if (e.Type == "ARC" || e.Type == "CIRCLE")
                    {
                        NestVector3 entityNormal = GetEntityExtrusionNormal(e);
                        double cx, cy, elevation;
                        if (!TryGetEntityNumber(e, 10, 0, out cx) ||
                            !TryGetEntityNumber(e, 20, 0, out cy))
                            throw new InvalidDataException("مرکز ARC/CIRCLE در DXF ناقص است.");
                        if (!TryGetEntityNumber(e, 30, 0, out elevation)) elevation = 0.0;
                        NestVector3 center = ProjectOcsPointToLocal(cx, cy, elevation,
                            entityNormal, axisX, axisY, normal, planeOffset);
                        SetEntityNumber(copy, 10, center.X);
                        SetEntityNumber(copy, 20, center.Y);
                        SetEntityNumber(copy, 30, 0.0);

                        if (e.Type == "ARC")
                        {
                            double startAngle, endAngle;
                            if (!TryGetEntityNumber(e, 50, 0, out startAngle) ||
                                !TryGetEntityNumber(e, 51, 0, out endAngle))
                                throw new InvalidDataException("زاویه ARC در DXF ناقص است.");
                            double mappedStart = MapOcsAngleToLocal(startAngle,
                                entityNormal, axisX, axisY);
                            double mappedEnd = MapOcsAngleToLocal(endAngle,
                                entityNormal, axisX, axisY);
                            if (NestDot(entityNormal, normal) < 0.0)
                            {
                                double swap = mappedStart;
                                mappedStart = mappedEnd;
                                mappedEnd = swap;
                            }
                            SetEntityNumber(copy, 50, mappedStart);
                            SetEntityNumber(copy, 51, mappedEnd);
                        }
                    }
                    else if (e.Type == "LWPOLYLINE")
                    {
                        NestVector3 entityNormal = GetEntityExtrusionNormal(e);
                        double elevation;
                        if (!TryGetEntityNumber(e, 38, 0, out elevation)) elevation = 0.0;
                        ProjectOcsCoordinatePairs(copy, 10, 20, elevation,
                            entityNormal, axisX, axisY, normal, planeOffset);
                        SetEntityNumber(copy, 38, 0.0);
                        if (NestDot(entityNormal, normal) < 0.0)
                            InvertPolylineBulges(copy);
                    }
                    else if (e.Type == "POLYLINE")
                    {
                        polylineNormal = GetEntityExtrusionNormal(e);
                        if (!TryGetEntityNumber(e, 30, 0, out polylineElevation))
                            polylineElevation = 0.0;
                        polylineOrientation = NestDot(polylineNormal, normal);
                        if (Math.Abs(polylineOrientation) < 0.999999)
                            throw new InvalidDataException("صفحه POLYLINE با صفحه مشترک قطعه هم‌جهت نیست.");
                        SetEntityNumber(copy, 30, 0.0);
                        insidePolyline = true;
                    }
                    else if (e.Type == "VERTEX" && insidePolyline)
                    {
                        ProjectOcsCoordinatePairs(copy, 10, 20, polylineElevation,
                            polylineNormal, axisX, axisY, normal, planeOffset);
                        SetEntityNumber(copy, 30, 0.0);
                        if (polylineOrientation < 0.0)
                            InvertPolylineBulges(copy);
                    }
                    else if (e.Type == "SEQEND")
                    {
                        insidePolyline = false;
                    }

                    result.Add(copy);
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "تبدیل هندسه به صفحه دوبعدی ناموفق بود: " + ex.Message;
                return false;
            }
        }

        private void SetEntityNumber(DxfEntity entity, int code, double value)
        {
            bool found = false;
            foreach (DxfPair pair in entity.Pairs)
                if (pair.Code == code) { pair.Value = FormatDxfNumber(value); found = true; }
            if (!found) entity.Pairs.Add(new DxfPair(code, FormatDxfNumber(value)));
        }

        private void ProjectWcsPoint(DxfEntity entity, int xCode, int yCode, int zCode,
            NestVector3 axisX, NestVector3 axisY, NestVector3 normal, double planeOffset)
        {
            double x, y, z;
            if (!TryGetEntityNumber(entity, xCode, 0, out x) ||
                !TryGetEntityNumber(entity, yCode, 0, out y)) return;
            if (!TryGetEntityNumber(entity, zCode, 0, out z)) z = 0.0;
            NestVector3 point = new NestVector3(x, y, z);
            if (Math.Abs(NestDot(point, normal) - planeOffset) > 0.05)
                throw new InvalidDataException("هندسه سه‌بعدی قطعه هم‌صفحه نیست و نمی‌توان آن را با اطمینان تخت کرد.");
            SetEntityNumber(entity, xCode, NestDot(point, axisX));
            SetEntityNumber(entity, yCode, NestDot(point, axisY));
            SetEntityNumber(entity, zCode, 0.0);
        }

        private bool FlattenDxfSpline(DxfEntity spline, NestVector3 axisX, NestVector3 axisY,
            NestVector3 normal, double planeOffset, out List<DxfEntity> lines, out string error)
        {
            lines = new List<DxfEntity>();
            error = "";
            try
            {
                int degree = 3;
                double degreeValue;
                if (TryGetEntityNumber(spline, 71, 0, out degreeValue)) degree = (int)degreeValue;
                List<NestVector3> controls = new List<NestVector3>();
                List<double> knots = new List<double>();
                List<double> weights = new List<double>();
                List<NestVector3> fit = new List<NestVector3>();
                List<double> tx = new List<double>(), ty = new List<double>(), tz = new List<double>();
                foreach (DxfPair pair in spline.Pairs)
                {
                    double v;
                    if (pair.Code == 40 && Double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) knots.Add(v);
                    else if (pair.Code == 41 && Double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) weights.Add(v);
                    else if (pair.Code == 10 && Double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) tx.Add(v);
                    else if (pair.Code == 20 && Double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) ty.Add(v);
                    else if (pair.Code == 30 && Double.TryParse(pair.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) tz.Add(v);
                }
                for (int i = 0; i < Math.Min(tx.Count, ty.Count); i++)
                    controls.Add(new NestVector3(tx[i], ty[i], i < tz.Count ? tz[i] : 0.0));

                if (controls.Count < degree + 1 || degree < 1 || degree > 10 || knots.Count != controls.Count + degree + 1)
                {
                    error = "ساختار SPLINE ناقص یا نامعتبر است (درجه، نقاط کنترل یا Knotها).";
                    return false;
                }
                if (weights.Count != 0 && weights.Count != controls.Count)
                {
                    error = "تعداد وزن‌های SPLINE با نقاط کنترل برابر نیست.";
                    return false;
                }
                double t0 = knots[degree];
                double t1 = knots[controls.Count];
                if (t1 <= t0) { error = "محدوده پارامتری SPLINE نامعتبر است."; return false; }

                List<double> parameters = new List<double>();
                parameters.Add(t0);
                for (int i = degree + 1; i < controls.Count + 1; i++)
                {
                    if (knots[i] > knots[i - 1] + 1e-12)
                    {
                        for (int k = 1; k <= 8; k++)
                            parameters.Add(knots[i - 1] + (knots[i] - knots[i - 1]) * k / 8.0);
                    }
                }
                if (parameters[parameters.Count - 1] < t1) parameters.Add(t1);

                List<NestVector3> sampled = new List<NestVector3>();
                if (parameters.Count > 0)
                    sampled.Add(EvaluateRationalSpline(controls, knots, weights, degree, parameters[0]));
                for (int pi = 0; pi + 1 < parameters.Count; pi++)
                {
                    NestVector3 aPoint = EvaluateRationalSpline(controls, knots, weights, degree, parameters[pi]);
                    NestVector3 bPoint = EvaluateRationalSpline(controls, knots, weights, degree, parameters[pi + 1]);
                    SubdivideSplineSegment(controls, knots, weights, degree,
                        parameters[pi], parameters[pi + 1], aPoint, bPoint, 0, sampled);
                }
                if (sampled.Count < 2) { error = "نمونه‌برداری SPLINE ناموفق بود."; return false; }

                string layer = GetR12EntityValue(spline, 8, "0");
                string ltype = GetR12EntityValue(spline, 6, "BYLAYER");
                for (int i = 0; i + 1 < sampled.Count; i++)
                {
                    NestVector3 a = sampled[i], b = sampled[i + 1];
                    if (Math.Abs(NestDot(a, normal) - planeOffset) > 0.05 ||
                        Math.Abs(NestDot(b, normal) - planeOffset) > 0.05)
                        throw new InvalidDataException("SPLINE خارج از صفحه مشترک قطعه است.");
                    double ax = NestDot(a, axisX), ay = NestDot(a, axisY);
                    double bx = NestDot(b, axisX), by = NestDot(b, axisY);
                    if (Math.Sqrt((bx-ax)*(bx-ax)+(by-ay)*(by-ay)) < 0.00001) continue;
                    DxfEntity line = new DxfEntity();
                    line.Type = "LINE";
                    line.Pairs.Add(new DxfPair(0, "LINE"));
                    line.Pairs.Add(new DxfPair(8, layer));
                    line.Pairs.Add(new DxfPair(6, ltype));
                    line.Pairs.Add(new DxfPair(10, FormatDxfNumber(ax)));
                    line.Pairs.Add(new DxfPair(20, FormatDxfNumber(ay)));
                    line.Pairs.Add(new DxfPair(30, "0"));
                    line.Pairs.Add(new DxfPair(11, FormatDxfNumber(bx)));
                    line.Pairs.Add(new DxfPair(21, FormatDxfNumber(by)));
                    line.Pairs.Add(new DxfPair(31, "0"));
                    lines.Add(line);
                }
                if (lines.Count == 0) { error = "SPLINE پس از تبدیل، طول قابل استفاده‌ای ندارد."; return false; }
                return true;
            }
            catch (Exception ex) { error = "تبدیل SPLINE ناموفق بود: " + ex.Message; return false; }
        }

        private void SubdivideSplineSegment(List<NestVector3> cp, List<double> knots,
            List<double> weights, int degree, double ta, double tb,
            NestVector3 a, NestVector3 b, int depth, List<NestVector3> output)
        {
            double tm = (ta + tb) * 0.5;
            NestVector3 mid = EvaluateRationalSpline(cp, knots, weights, degree, tm);
            double dx = b.X - a.X, dy = b.Y - a.Y, dz = b.Z - a.Z;
            double length2 = dx * dx + dy * dy + dz * dz;
            double u = length2 < 1e-20 ? 0.0 :
                ((mid.X - a.X) * dx + (mid.Y - a.Y) * dy + (mid.Z - a.Z) * dz) / length2;
            if (u < 0.0) u = 0.0;
            if (u > 1.0) u = 1.0;
            double ex = mid.X - (a.X + u * dx);
            double ey = mid.Y - (a.Y + u * dy);
            double ez = mid.Z - (a.Z + u * dz);
            double deviation = Math.Sqrt(ex * ex + ey * ey + ez * ez);
            if (deviation > 0.05)
            {
                if (depth >= 20)
                    throw new InvalidDataException(
                        "SPLINE به تلرانس 0.05 میلی‌متر نرسید؛ برای جلوگیری از خطای برش، قطعه رد شد.");
                SubdivideSplineSegment(cp, knots, weights, degree, ta, tm, a, mid, depth + 1, output);
                SubdivideSplineSegment(cp, knots, weights, degree, tm, tb, mid, b, depth + 1, output);
            }
            else
            {
                output.Add(b);
            }
        }

        private NestVector3 EvaluateRationalSpline(List<NestVector3> cp, List<double> knots,
            List<double> weights, int degree, double t)
        {
            int n = cp.Count - 1;
            int span = n;
            if (t < knots[n + 1])
            {
                for (int i = degree; i <= n; i++)
                    if (t >= knots[i] && t < knots[i + 1]) { span = i; break; }
            }
            double[,] d = new double[degree + 1, 4];
            for (int j = 0; j <= degree; j++)
            {
                int ix = span - degree + j;
                double w = weights.Count == cp.Count ? weights[ix] : 1.0;
                d[j, 0] = cp[ix].X * w; d[j, 1] = cp[ix].Y * w;
                d[j, 2] = cp[ix].Z * w; d[j, 3] = w;
            }
            for (int r = 1; r <= degree; r++)
                for (int j = degree; j >= r; j--)
                {
                    int ix = span - degree + j;
                    double den = knots[ix + degree - r + 1] - knots[ix];
                    double alpha = Math.Abs(den) < 1e-14 ? 0.0 : (t - knots[ix]) / den;
                    for (int c = 0; c < 4; c++) d[j, c] = (1.0 - alpha) * d[j - 1, c] + alpha * d[j, c];
                }
            double ww = d[degree, 3];
            if (Math.Abs(ww) < 1e-14) throw new InvalidDataException("وزن SPLINE صفر یا نامعتبر است.");
            return new NestVector3(d[degree, 0] / ww, d[degree, 1] / ww, d[degree, 2] / ww);
        }

        private NestPart ReadNestingDxf(string path, out string error)
        {
            error = "";

            try
            {
                string[] lines = File.ReadAllLines(path);
                if (lines.Length < 4)
                {
                    error = "فایل خالی یا ناقص است.";
                    return null;
                }

                List<DxfPair> allPairs = new List<DxfPair>();
                for (int i = 0; i + 1 < lines.Length; i += 2)
                {
                    string codeText = lines[i].Trim().Trim('\uFEFF');
                    int code;
                    if (!Int32.TryParse(codeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out code))
                        continue;
                    allPairs.Add(new DxfPair(code, lines[i + 1].Trim()));
                }

                int entityStart = -1;
                for (int i = 0; i + 1 < allPairs.Count; i++)
                {
                    if (allPairs[i].Code == 0 &&
                        String.Equals(allPairs[i].Value, "SECTION", StringComparison.OrdinalIgnoreCase) &&
                        allPairs[i + 1].Code == 2 &&
                        String.Equals(allPairs[i + 1].Value, "ENTITIES", StringComparison.OrdinalIgnoreCase))
                    {
                        entityStart = i + 2;
                        break;
                    }
                }

                if (entityStart < 0)
                {
                    error = "بخش ENTITIES در DXF پیدا نشد.";
                    return null;
                }

                List<DxfEntity> entities = new List<DxfEntity>();
                DxfEntity current = null;

                for (int i = entityStart; i < allPairs.Count; i++)
                {
                    DxfPair pair = allPairs[i];

                    if (pair.Code == 0)
                    {
                        if (String.Equals(pair.Value, "ENDSEC", StringComparison.OrdinalIgnoreCase))
                        {
                            if (current != null)
                                entities.Add(current);
                            current = null;
                            break;
                        }

                        if (current != null)
                            entities.Add(current);

                        current = new DxfEntity();
                        current.Type = pair.Value.ToUpperInvariant();
                        current.Pairs.Add(pair);
                    }
                    else if (current != null)
                    {
                        current.Pairs.Add(pair);
                    }
                }

                if (entities.Count == 0)
                {
                    error = "هیچ موجودیت هندسی در DXF پیدا نشد.";
                    return null;
                }

                // Normalize all coplanar geometry into one local XY plane before
                // measuring or nesting. SPLINE entities are flattened to LINEs
                // because the final writer intentionally emits AutoCAD R12.
                List<DxfEntity> normalizedEntities;
                string normalizeError;
                if (!NormalizeNestingEntities(entities, out normalizedEntities, out normalizeError))
                {
                    error = normalizeError;
                    return null;
                }
                entities = normalizedEntities;

                HashSet<string> supported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                supported.Add("LINE");
                supported.Add("ARC");
                supported.Add("CIRCLE");
                supported.Add("LWPOLYLINE");
                supported.Add("POLYLINE");
                supported.Add("VERTEX");
                supported.Add("SEQEND");
                supported.Add("POINT");
                supported.Add("SOLID");
                supported.Add("TRACE");
                supported.Add("3DFACE");

                HashSet<string> unsupported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (DxfEntity entity in entities)
                {
                    if (!supported.Contains(entity.Type))
                        unsupported.Add(entity.Type);
                }

                if (unsupported.Count > 0)
                {
                    string names = "";
                    foreach (string name in unsupported)
                        names += (String.IsNullOrEmpty(names) ? "" : ", ") + name;
                    error = "نوع موجودیت پشتیبانی‌نشده در DXF وجود دارد: " + names +
                        ". برای جلوگیری از حذف یا جابه‌جایی ناقص هندسه، این قطعه وارد چیدمان نشد.";
                    return null;
                }

                // Bulge غیرصفر در Polyline یعنی قوس درون خود Polyline ذخیره شده است.
                // تا زمانی که محاسبه دقیق قوس‌های Bulge اضافه نشده، آن را رد می‌کنیم
                // تا فاصله و عدم برخورد قطعات به‌اشتباه تضمین نشود.
                foreach (DxfEntity entity in entities)
                {
                    if (entity.Type != "LWPOLYLINE" && entity.Type != "VERTEX")
                        continue;

                    foreach (DxfPair pair in entity.Pairs)
                    {
                        if (pair.Code == 42)
                        {
                            double bulge;
                            if (Double.TryParse(pair.Value, NumberStyles.Float,
                                CultureInfo.InvariantCulture, out bulge) &&
                                Math.Abs(bulge) > 0.0000001)
                            {
                                error = "این قطعه دارای قوس Bulge داخل Polyline است؛ " +
                                    "این نوع قوس در نسخه فعلی چیدمان پشتیبانی نمی‌شود.";
                                return null;
                            }
                        }
                    }
                }

                // Curve-fit / spline-fit در LWPOLYLINE بدون تبدیل منحنی به خط قابل حفظ نیست.
                foreach (DxfEntity entity in entities)
                {
                    if (entity.Type == "LWPOLYLINE")
                    {
                        double lwFlagsValue;
                        if (TryGetEntityNumber(entity, 70, 0, out lwFlagsValue))
                        {
                            int lwFlags = (int)lwFlagsValue;
                            if ((lwFlags & (2 | 4)) != 0)
                            {
                                error = "این LWPOLYLINE دارای Curve-fit یا Spline-fit است؛ " +
                                    "برای جلوگیری از تغییر شکل، وارد Nesting نشد.";
                                return null;
                            }
                        }
                    }

                    if (entity.Type == "VERTEX")
                    {
                        double vertexFlagsValue;
                        if (TryGetEntityNumber(entity, 70, 0, out vertexFlagsValue) &&
                            ((int)vertexFlagsValue) != 0)
                        {
                            error = "یکی از VERTEXها دارای فلگ منحنی، سه‌بعدی یا Mesh است؛ " +
                                "این قطعه به‌صورت امن قابل تبدیل به DXF R12 نیست.";
                            return null;
                        }
                    }
                }

                // بررسی توالی POLYLINE / VERTEX / SEQEND برای جلوگیری از تولید DXF خراب.
                bool insidePolyline = false;
                int polylineVertexCount = 0;
                foreach (DxfEntity entity in entities)
                {
                    if (entity.Type == "POLYLINE")
                    {
                        if (insidePolyline)
                        {
                            error = "ساختار POLYLINE در DXF تودرتو یا ناقص است.";
                            return null;
                        }
                        insidePolyline = true;
                        polylineVertexCount = 0;
                    }
                    else if (entity.Type == "VERTEX")
                    {
                        if (!insidePolyline)
                        {
                            error = "VERTEX بدون POLYLINE والد در DXF پیدا شد.";
                            return null;
                        }
                        polylineVertexCount++;
                    }
                    else if (entity.Type == "SEQEND")
                    {
                        if (!insidePolyline || polylineVertexCount < 2)
                        {
                            error = "ساختار SEQEND یا تعداد رأس‌های POLYLINE نامعتبر است.";
                            return null;
                        }
                        insidePolyline = false;
                        polylineVertexCount = 0;
                    }
                    else if (insidePolyline)
                    {
                        error = "بین POLYLINE و SEQEND موجودیت غیرمنتظره‌ای در DXF وجود دارد.";
                        return null;
                    }
                }

                if (insidePolyline)
                {
                    error = "برای یکی از POLYLINEها، SEQEND در DXF پیدا نشد.";
                    return null;
                }

                // Geometry has already been projected into the common local XY plane.
                foreach (DxfEntity entity in entities)
                {
                    if (entity.Type == "POLYLINE")
                    {
                        double flagsValue;
                        if (TryGetEntityNumber(entity, 70, 0, out flagsValue))
                        {
                            int flags = (int)flagsValue;
                            if ((flags & (2 | 4 | 8 | 16 | 32 | 64)) != 0)
                            {
                                error = "این فایل دارای POLYLINE سه‌بعدی، Mesh یا Curve/Spline-fit است؛ " +
                                    "برای جلوگیری از تغییر شکل، وارد Nesting نشد.";
                                return null;
                            }
                        }
                    }
                }

                bool hasBounds = false;
                double minX = Double.MaxValue;
                double minY = Double.MaxValue;
                double maxX = Double.MinValue;
                double maxY = Double.MinValue;

                foreach (DxfEntity entity in entities)
                {
                    if (entity.Type == "SEQEND" || entity.Type == "POLYLINE")
                        continue;

                    if (entity.Type == "CIRCLE" || entity.Type == "ARC")
                    {
                        double cx;
                        double cy;
                        double radius;

                        if (!TryGetEntityNumber(entity, 10, 0, out cx) ||
                            !TryGetEntityNumber(entity, 20, 0, out cy) ||
                            !TryGetEntityNumber(entity, 40, 0, out radius) ||
                            radius <= 0.0)
                        {
                            error = "مختصات یا شعاع دایره/کمان در DXF ناقص یا نامعتبر است.";
                            return null;
                        }

                        if (entity.Type == "CIRCLE")
                        {
                            AddBoundsPoint(cx - radius, cy - radius, ref hasBounds,
                                ref minX, ref minY, ref maxX, ref maxY);
                            AddBoundsPoint(cx + radius, cy + radius, ref hasBounds,
                                ref minX, ref minY, ref maxX, ref maxY);
                        }
                        else
                        {
                            double startAngle;
                            double endAngle;
                            if (!TryGetEntityNumber(entity, 50, 0, out startAngle) ||
                                !TryGetEntityNumber(entity, 51, 0, out endAngle))
                            {
                                error = "زاویه شروع یا پایان ARC در DXF موجود نیست.";
                                return null;
                            }

                            AddArcBounds(cx, cy, radius, startAngle, endAngle,
                                ref hasBounds, ref minX, ref minY, ref maxX, ref maxY);
                        }
                    }
                    else
                    {
                        List<double> xs = new List<double>();
                        List<double> ys = new List<double>();
                        GetEntityCoordinatePairs(entity, xs, ys);

                        for (int i = 0; i < xs.Count && i < ys.Count; i++)
                        {
                            AddBoundsPoint(xs[i], ys[i], ref hasBounds,
                                ref minX, ref minY, ref maxX, ref maxY);
                        }
                    }
                }

                if (!hasBounds || maxX - minX <= 0.0001 || maxY - minY <= 0.0001)
                {
                    error = "ابعاد هندسی قطعه قابل تشخیص نیست.";
                    return null;
                }

                NestPart part = new NestPart();
                part.Entities = entities;
                part.MinX = minX;
                part.MinY = minY;
                part.MaxX = maxX;
                part.MaxY = maxY;
                part.Width = maxX - minX;
                part.Height = maxY - minY;
                part.Quantity = 1;
                return part;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private int AddCoordinateCodeBounds(
            DxfEntity entity,
            int xCode,
            int yCode,
            ref bool hasBounds,
            ref double minX,
            ref double minY,
            ref double maxX,
            ref double maxY)
        {
            List<double> xs = new List<double>();
            List<double> ys = new List<double>();

            foreach (DxfPair pair in entity.Pairs)
            {
                if (pair.Code == xCode)
                {
                    double value;
                    if (!Double.TryParse(pair.Value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out value))
                        return 0;
                    xs.Add(value);
                }
                else if (pair.Code == yCode)
                {
                    double value;
                    if (!Double.TryParse(pair.Value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out value))
                        return 0;
                    ys.Add(value);
                }
            }

            int count = Math.Min(xs.Count, ys.Count);
            for (int i = 0; i < count; i++)
            {
                AddBoundsPoint(xs[i], ys[i], ref hasBounds,
                    ref minX, ref minY, ref maxX, ref maxY);
            }
            return count;
        }

        private void AddBoundsPoint(
            double x, double y,
            ref bool hasBounds,
            ref double minX, ref double minY,
            ref double maxX, ref double maxY)
        {
            if (x < minX) minX = x;
            if (y < minY) minY = y;
            if (x > maxX) maxX = x;
            if (y > maxY) maxY = y;
            hasBounds = true;
        }

        private double NormalizeAngle360(double angle)
        {
            while (angle < 0.0)
                angle += 360.0;
            while (angle >= 360.0)
                angle -= 360.0;
            return angle;
        }

        private bool IsAngleOnArc(double angle, double startAngle, double endAngle)
        {
            double sweep = NormalizeAngle360(endAngle - startAngle);
            if (sweep < 0.0000001)
                sweep = 360.0;

            double relative = NormalizeAngle360(angle - startAngle);
            return relative <= sweep + 0.0000001;
        }

        private void AddArcBounds(
            double cx, double cy, double radius,
            double startAngle, double endAngle,
            ref bool hasBounds,
            ref double minX, ref double minY,
            ref double maxX, ref double maxY)
        {
            double[] angles = new double[]
            {
                startAngle, endAngle, 0.0, 90.0, 180.0, 270.0
            };

            for (int i = 0; i < angles.Length; i++)
            {
                double angle = NormalizeAngle360(angles[i]);
                if (i >= 2 && !IsAngleOnArc(angle, startAngle, endAngle))
                    continue;

                double radians = angle * Math.PI / 180.0;
                double x = cx + radius * Math.Cos(radians);
                double y = cy + radius * Math.Sin(radians);
                AddBoundsPoint(x, y, ref hasBounds,
                    ref minX, ref minY, ref maxX, ref maxY);
            }
        }

        private bool TryGetEntityNumber(
            DxfEntity entity, int code, int occurrence, out double value)
        {
            value = 0;
            int found = 0;
            foreach (DxfPair pair in entity.Pairs)
            {
                if (pair.Code == code)
                {
                    if (found == occurrence)
                        return Double.TryParse(pair.Value, NumberStyles.Float,
                            CultureInfo.InvariantCulture, out value);
                    found++;
                }
            }
            return false;
        }

        private void GetEntityCoordinatePairs(
            DxfEntity entity, List<double> xs, List<double> ys)
        {
            for (int xCode = 10; xCode <= 18; xCode++)
            {
                List<int> xIndexes = new List<int>();
                List<int> yIndexes = new List<int>();

                for (int i = 0; i < entity.Pairs.Count; i++)
                {
                    if (entity.Pairs[i].Code == xCode)
                        xIndexes.Add(i);
                    else if (entity.Pairs[i].Code == xCode + 10)
                        yIndexes.Add(i);
                }

                int count = Math.Min(xIndexes.Count, yIndexes.Count);
                for (int i = 0; i < count; i++)
                {
                    double x;
                    double y;
                    if (Double.TryParse(entity.Pairs[xIndexes[i]].Value,
                        NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
                        Double.TryParse(entity.Pairs[yIndexes[i]].Value,
                        NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                    {
                        xs.Add(x);
                        ys.Add(y);
                    }
                }
            }
        }

        private NestLayout ChooseNestingLayout(List<NestItem> items, int sheetMode)
        {
            if (sheetMode == 0)
                return PackOnSingleSheet(items, 1250.0, 2500.0);

            if (sheetMode == 1)
                return PackOnSingleSheet(items, 1000.0, 2000.0);

            NestLayout large = PackOnSingleSheet(items, 1250.0, 2500.0);
            NestLayout small = PackOnSingleSheet(items, 1000.0, 2000.0);

            if (large == null || large.Placements.Count == 0)
                return small;
            if (small == null || small.Placements.Count == 0)
                return large;

            if (large.Placements.Count > small.Placements.Count)
                return large;
            if (small.Placements.Count > large.Placements.Count)
                return small;

            double largeUnused =
                (large.SheetWidth * large.SheetHeight) - large.UsedPartArea;
            double smallUnused =
                (small.SheetWidth * small.SheetHeight) - small.UsedPartArea;

            if (largeUnused < smallUnused - NestingEpsilon)
                return large;
            if (smallUnused < largeUnused - NestingEpsilon)
                return small;

            return large.SheetWidth * large.SheetHeight <= small.SheetWidth * small.SheetHeight
                ? large : small;
        }

        private NestLayout PackOnSingleSheet(
            List<NestItem> sourceItems, double sheetWidth, double sheetHeight)
        {
            // Evaluate bottom-left first so equal-quality layouts are arranged
            // from the lower edge of the sheet upward. Keep the original
            // best-short-side-fit strategies as alternatives to avoid losing
            // pieces when a pure bottom-left choice packs fewer parts.
            NestLayout best = PackOnSingleSheetStrategy(
                sourceItems, sheetWidth, sheetHeight, false, true
            );

            NestLayout[] alternatives = new NestLayout[]
            {
                PackOnSingleSheetStrategy(sourceItems, sheetWidth, sheetHeight, true, true),
                PackOnSingleSheetStrategy(sourceItems, sheetWidth, sheetHeight, false, false),
                PackOnSingleSheetStrategy(sourceItems, sheetWidth, sheetHeight, true, false)
            };

            for (int i = 0; i < alternatives.Length; i++)
            {
                if (IsBetterNestingLayout(alternatives[i], best))
                    best = alternatives[i];
            }

            return best;
        }

        private bool IsBetterNestingLayout(NestLayout candidate, NestLayout current)
        {
            if (candidate == null || candidate.Placements == null || candidate.Placements.Count == 0)
                return false;
            if (current == null || current.Placements == null || current.Placements.Count == 0)
                return true;

            if (candidate.Placements.Count != current.Placements.Count)
                return candidate.Placements.Count > current.Placements.Count;

            if (candidate.UsedPartArea > current.UsedPartArea + NestingEpsilon)
                return true;

            // On an equal piece count and equal occupied part area, keep the
            // first candidate: the bottom-left strategy is evaluated first.
            return false;
        }

        private NestLayout PackOnSingleSheetStrategy(
            List<NestItem> sourceItems, double sheetWidth, double sheetHeight,
            bool preferRotation, bool preferBottomLeft)
        {
            NestLayout layout = new NestLayout();
            layout.SheetWidth = sheetWidth;
            layout.SheetHeight = sheetHeight;

            double freeWidth = sheetWidth - (2.0 * NestingEdge) + NestingGap;
            double freeHeight = sheetHeight - (2.0 * NestingEdge) + NestingGap;

            if (freeWidth <= 0 || freeHeight <= 0)
                return layout;

            List<NestRect> freeRects = new List<NestRect>();
            freeRects.Add(new NestRect(NestingEdge, NestingEdge, freeWidth, freeHeight));

            List<NestItem> remaining = new List<NestItem>(sourceItems);

            while (remaining.Count > 0)
            {
                NestPlacement bestPlacement = null;
                NestRect bestUsedRect = null;
                double bestShortSide = Double.MaxValue;
                double bestLongSide = Double.MaxValue;
                double bestAreaFit = Double.MaxValue;
                double bestPlacementY = Double.MaxValue;
                double bestPlacementX = Double.MaxValue;
                int bestRotationPenalty = Int32.MaxValue;

                foreach (NestItem item in remaining)
                {
                    double originalWidth = item.Part.Width;
                    double originalHeight = item.Part.Height;

                    for (int freeIndex = 0; freeIndex < freeRects.Count; freeIndex++)
                    {
                        NestRect free = freeRects[freeIndex];

                        for (int rotation = 0; rotation < 2; rotation++)
                        {
                            bool rotated = rotation == 1;
                            double partWidth = rotated ? originalHeight : originalWidth;
                            double partHeight = rotated ? originalWidth : originalHeight;
                            double usedWidth = partWidth + NestingGap;
                            double usedHeight = partHeight + NestingGap;

                            if (usedWidth > free.Width + NestingEpsilon ||
                                usedHeight > free.Height + NestingEpsilon)
                                continue;

                            double leftoverHorizontal = free.Width - usedWidth;
                            double leftoverVertical = free.Height - usedHeight;
                            double shortSide = Math.Min(leftoverHorizontal, leftoverVertical);
                            double longSide = Math.Max(leftoverHorizontal, leftoverVertical);
                            double areaFit = (free.Width * free.Height) - (usedWidth * usedHeight);

                            int rotationPenalty = (rotated == preferRotation) ? 0 : 1;
                            bool better = false;
                            if (rotationPenalty < bestRotationPenalty)
                                better = true;
                            else if (rotationPenalty == bestRotationPenalty && preferBottomLeft &&
                                free.Y < bestPlacementY - NestingEpsilon)
                                better = true;
                            else if (rotationPenalty == bestRotationPenalty && preferBottomLeft &&
                                Math.Abs(free.Y - bestPlacementY) <= NestingEpsilon &&
                                free.X < bestPlacementX - NestingEpsilon)
                                better = true;
                            else if (rotationPenalty == bestRotationPenalty &&
                                (!preferBottomLeft ||
                                 (Math.Abs(free.Y - bestPlacementY) <= NestingEpsilon &&
                                  Math.Abs(free.X - bestPlacementX) <= NestingEpsilon)) &&
                                shortSide < bestShortSide - NestingEpsilon)
                                better = true;
                            else if (rotationPenalty == bestRotationPenalty &&
                                (!preferBottomLeft ||
                                 (Math.Abs(free.Y - bestPlacementY) <= NestingEpsilon &&
                                  Math.Abs(free.X - bestPlacementX) <= NestingEpsilon)) &&
                                Math.Abs(shortSide - bestShortSide) <= NestingEpsilon &&
                                longSide < bestLongSide - NestingEpsilon)
                                better = true;
                            else if (rotationPenalty == bestRotationPenalty &&
                                (!preferBottomLeft ||
                                 (Math.Abs(free.Y - bestPlacementY) <= NestingEpsilon &&
                                  Math.Abs(free.X - bestPlacementX) <= NestingEpsilon)) &&
                                Math.Abs(shortSide - bestShortSide) <= NestingEpsilon &&
                                Math.Abs(longSide - bestLongSide) <= NestingEpsilon &&
                                areaFit < bestAreaFit - NestingEpsilon)
                                better = true;

                            if (better)
                            {
                                bestRotationPenalty = rotationPenalty;
                                bestShortSide = shortSide;
                                bestLongSide = longSide;
                                bestAreaFit = areaFit;
                                bestPlacementY = free.Y;
                                bestPlacementX = free.X;

                                bestPlacement = new NestPlacement();
                                bestPlacement.Item = item;
                                bestPlacement.X = free.X;
                                bestPlacement.Y = free.Y;
                                bestPlacement.Rotated90 = rotated;

                                bestUsedRect = new NestRect(
                                    free.X, free.Y, usedWidth, usedHeight
                                );
                            }
                        }
                    }
                }

                if (bestPlacement == null || bestUsedRect == null)
                    break;

                layout.Placements.Add(bestPlacement);
                layout.UsedPartArea += bestPlacement.Item.Part.Width * bestPlacement.Item.Part.Height;
                remaining.Remove(bestPlacement.Item);

                SplitFreeRectangles(freeRects, bestUsedRect);
            }

            return layout;
        }

        private void SplitFreeRectangles(
            List<NestRect> freeRects, NestRect usedRect)
        {
            List<NestRect> newRects = new List<NestRect>();

            foreach (NestRect free in freeRects)
            {
                bool intersects =
                    usedRect.X < free.X + free.Width - NestingEpsilon &&
                    usedRect.X + usedRect.Width > free.X + NestingEpsilon &&
                    usedRect.Y < free.Y + free.Height - NestingEpsilon &&
                    usedRect.Y + usedRect.Height > free.Y + NestingEpsilon;

                if (!intersects)
                {
                    newRects.Add(free);
                    continue;
                }

                if (usedRect.X > free.X + NestingEpsilon &&
                    usedRect.X < free.X + free.Width - NestingEpsilon)
                {
                    newRects.Add(new NestRect(
                        free.X, free.Y,
                        usedRect.X - free.X, free.Height
                    ));
                }

                if (usedRect.X + usedRect.Width < free.X + free.Width - NestingEpsilon)
                {
                    newRects.Add(new NestRect(
                        usedRect.X + usedRect.Width, free.Y,
                        free.X + free.Width - (usedRect.X + usedRect.Width), free.Height
                    ));
                }

                if (usedRect.Y > free.Y + NestingEpsilon &&
                    usedRect.Y < free.Y + free.Height - NestingEpsilon)
                {
                    newRects.Add(new NestRect(
                        free.X, free.Y, free.Width, usedRect.Y - free.Y
                    ));
                }

                if (usedRect.Y + usedRect.Height < free.Y + free.Height - NestingEpsilon)
                {
                    newRects.Add(new NestRect(
                        free.X, usedRect.Y + usedRect.Height, free.Width,
                        free.Y + free.Height - (usedRect.Y + usedRect.Height)
                    ));
                }
            }

            for (int i = newRects.Count - 1; i >= 0; i--)
            {
                if (newRects[i].Width <= NestingEpsilon ||
                    newRects[i].Height <= NestingEpsilon)
                {
                    newRects.RemoveAt(i);
                    continue;
                }

                bool contained = false;
                for (int j = 0; j < newRects.Count; j++)
                {
                    if (i == j)
                        continue;

                    if (IsRectContained(newRects[i], newRects[j]))
                    {
                        contained = true;
                        break;
                    }
                }

                if (contained)
                    newRects.RemoveAt(i);
            }

            freeRects.Clear();
            freeRects.AddRange(newRects);
        }

        private bool IsRectContained(NestRect a, NestRect b)
        {
            return a.X >= b.X - NestingEpsilon &&
                a.Y >= b.Y - NestingEpsilon &&
                a.X + a.Width <= b.X + b.Width + NestingEpsilon &&
                a.Y + a.Height <= b.Y + b.Height + NestingEpsilon;
        }

        private bool WriteNestingDxf(
            string path, NestLayout layout, out string error)
        {
            error = "";

            try
            {
                if (layout == null || layout.Placements == null ||
                    layout.Placements.Count == 0)
                {
                    error = "هیچ قطعه‌ای برای نوشتن در DXF وجود ندارد.";
                    return false;
                }

                HashSet<string> sourceLayers =
                    new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                sourceLayers.Add("0");
                sourceLayers.Add("CUT");
                sourceLayers.Add("BEND");
                sourceLayers.Add("OTHER");

                foreach (NestPlacement placement in layout.Placements)
                {
                    foreach (DxfEntity entity in placement.Item.Part.Entities)
                    {
                        foreach (DxfPair pair in entity.Pairs)
                        {
                            if (pair.Code == 8 && !String.IsNullOrEmpty(pair.Value))
                                sourceLayers.Add(pair.Value);
                        }
                    }
                }

                Dictionary<string, string> layerMap =
                    BuildSrfLayerNameMap(sourceLayers);

                using (StreamWriter writer = new StreamWriter(
                    path, false, Encoding.ASCII))
                {
                    // HEADER - AutoCAD R12 / AC1009
                    WriteDxfPair(writer, 0, "SECTION");
                    WriteDxfPair(writer, 2, "HEADER");
                    WriteDxfPair(writer, 9, "$ACADVER");
                    WriteDxfPair(writer, 1, "AC1009");
                    WriteDxfPair(writer, 9, "$INSBASE");
                    WriteDxfPair(writer, 10, "0.0");
                    WriteDxfPair(writer, 20, "0.0");
                    WriteDxfPair(writer, 30, "0.0");
                    WriteDxfPair(writer, 9, "$EXTMIN");
                    WriteDxfPair(writer, 10, "0.0");
                    WriteDxfPair(writer, 20, "0.0");
                    WriteDxfPair(writer, 30, "0.0");
                    WriteDxfPair(writer, 9, "$EXTMAX");
                    WriteDxfPair(writer, 10, FormatDxfNumber(layout.SheetWidth));
                    WriteDxfPair(writer, 20, FormatDxfNumber(layout.SheetHeight));
                    WriteDxfPair(writer, 30, "0.0");
                    WriteDxfPair(writer, 9, "$LIMMIN");
                    WriteDxfPair(writer, 10, "0.0");
                    WriteDxfPair(writer, 20, "0.0");
                    WriteDxfPair(writer, 9, "$LIMMAX");
                    WriteDxfPair(writer, 10, FormatDxfNumber(layout.SheetWidth));
                    WriteDxfPair(writer, 20, FormatDxfNumber(layout.SheetHeight));
                    WriteDxfPair(writer, 9, "$LUNITS");
                    WriteDxfPair(writer, 70, "2");
                    WriteDxfPair(writer, 9, "$LUPREC");
                    WriteDxfPair(writer, 70, "4");
                    WriteDxfPair(writer, 9, "$TILEMODE");
                    WriteDxfPair(writer, 70, "1");
                    WriteDxfPair(writer, 9, "$CLAYER");
                    WriteDxfPair(writer, 8, "0");
                    WriteDxfPair(writer, 0, "ENDSEC");

                    // TABLES: LTYPE must precede LAYER in DXF.
                    WriteDxfPair(writer, 0, "SECTION");
                    WriteDxfPair(writer, 2, "TABLES");
                    WriteR12LinetypeTable(writer);
                    WriteR12LayerTable(writer, layerMap);
                    WriteR12StyleTable(writer);
                    WriteR12AppIdTable(writer);
                    WriteDxfPair(writer, 0, "ENDSEC");

                    // No INSERT/block references are generated; keep an empty R12 BLOCKS section.
                    WriteDxfPair(writer, 0, "SECTION");
                    WriteDxfPair(writer, 2, "BLOCKS");
                    WriteDxfPair(writer, 0, "ENDSEC");

                    WriteDxfPair(writer, 0, "SECTION");
                    WriteDxfPair(writer, 2, "ENTITIES");

                    foreach (NestPlacement placement in layout.Placements)
                    {
                        foreach (DxfEntity entity in placement.Item.Part.Entities)
                        {
                            WriteR12TransformedEntity(
                                writer, entity, placement, layerMap);
                        }
                    }

                    WriteDxfPair(writer, 0, "ENDSEC");
                    WriteDxfPair(writer, 0, "EOF");
                    writer.Flush();
                }

                FileInfo info = new FileInfo(path);
                if (!info.Exists || info.Length < 100)
                {
                    error = "فایل DXF ساخته نشد یا اندازه آن غیرعادی و بسیار کوچک است.";
                    return false;
                }

                string[] verifyLines = File.ReadAllLines(path);
                if (verifyLines.Length < 20 ||
                    !String.Equals(verifyLines[verifyLines.Length - 1].Trim(),
                        "EOF", StringComparison.OrdinalIgnoreCase))
                {
                    error = "فایل DXF پس از تولید کامل نیست؛ نشانگر EOF پیدا نشد.";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.ToString();
                return false;
            }
        }

        private void WriteR12TableStart(
            StreamWriter writer, string tableName, int count)
        {
            WriteDxfPair(writer, 0, "TABLE");
            WriteDxfPair(writer, 2, tableName);
            WriteDxfPair(writer, 70, count.ToString(CultureInfo.InvariantCulture));
        }

        // SRF DXF layer convention:
        // CUT=white (ACI 7), BEND=red (ACI 1), OTHER=green (ACI 3).
        // Any source layer containing BEND/FOLD is routed to BEND before
        // the final DXF entity receives its explicit ACI color.
        private string GetSrfLayerCategory(string sourceLayer)
        {
            string name = (sourceLayer ?? "").Trim().ToUpperInvariant();

            if (name.IndexOf("BEND", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("FOLD", StringComparison.OrdinalIgnoreCase) >= 0)
                return "BEND";

            if (name == "0" || name == "CUT" ||
                name.IndexOf("CUT", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("SHEET-METAL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("SHEET_METAL", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("OUTLINE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("PROFILE", StringComparison.OrdinalIgnoreCase) >= 0 ||
                name.IndexOf("CONTOUR", StringComparison.OrdinalIgnoreCase) >= 0)
                return "CUT";

            if (name == "BEND" || name == "OTHER")
                return name;

            return "OTHER";
        }

        private Dictionary<string, string> BuildSrfLayerNameMap(
            HashSet<string> sourceNames)
        {
            Dictionary<string, string> map =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string sourceName in sourceNames)
                map[sourceName] = GetSrfLayerCategory(sourceName);

            map["CUT"] = "CUT";
            map["BEND"] = "BEND";
            map["OTHER"] = "OTHER";
            map["0"] = "CUT";
            return map;
        }

        private int GetSrfLayerColor(string layerName)
        {
            if (String.Equals(layerName, "BEND", StringComparison.OrdinalIgnoreCase))
                return 1; // red
            if (String.Equals(layerName, "OTHER", StringComparison.OrdinalIgnoreCase))
                return 3; // green
            return 7; // white
        }

        // Rewrites a SolidWorks-exported DXF so both its layer table and entity
        // group-8 references use the SRF CUT/BEND/OTHER layers and ACI colors.
        private bool ApplySrfDxfLayerStandards(string path, out string error)
        {
            error = "";
            try
            {
                string[] lines = File.ReadAllLines(path);
                if (lines.Length < 4 || (lines.Length % 2) != 0)
                {
                    error = "ساختار فایل DXF برای تنظیم رنگ لایه‌ها معتبر نیست.";
                    return false;
                }

                List<DxfPair> pairs = new List<DxfPair>();
                for (int i = 0; i + 1 < lines.Length; i += 2)
                {
                    int code;
                    if (!Int32.TryParse(lines[i].Trim().Trim('\uFEFF'),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out code))
                    {
                        error = "کد گروه نامعتبر در فایل DXF: " + lines[i];
                        return false;
                    }
                    pairs.Add(new DxfPair(code, lines[i + 1].Trim()));
                }

                int layerTableStart = -1;
                int layerTableEnd = -1;
                for (int i = 0; i + 1 < pairs.Count; i++)
                {
                    if (pairs[i].Code == 0 &&
                        String.Equals(pairs[i].Value, "TABLE", StringComparison.OrdinalIgnoreCase) &&
                        pairs[i + 1].Code == 2 &&
                        String.Equals(pairs[i + 1].Value, "LAYER", StringComparison.OrdinalIgnoreCase))
                    {
                        layerTableStart = i;
                        for (int j = i + 2; j < pairs.Count; j++)
                        {
                            if (pairs[j].Code == 0 &&
                                String.Equals(pairs[j].Value, "ENDTAB", StringComparison.OrdinalIgnoreCase))
                            {
                                layerTableEnd = j;
                                break;
                            }
                        }
                        break;
                    }
                }

                if (layerTableStart < 0 || layerTableEnd < 0)
                {
                    error = "جدول LAYER در DXF خروجی SolidWorks پیدا نشد یا ناقص است.";
                    return false;
                }

                // Replace the source layer records with exactly three standard records.
                List<DxfPair> standardLayerTable = new List<DxfPair>();
                standardLayerTable.Add(new DxfPair(0, "TABLE"));
                standardLayerTable.Add(new DxfPair(2, "LAYER"));
                standardLayerTable.Add(new DxfPair(70, "4"));
                string[] standardLayers = new string[] { "0", "CUT", "BEND", "OTHER" };
                foreach (string layer in standardLayers)
                {
                    standardLayerTable.Add(new DxfPair(0, "LAYER"));
                    standardLayerTable.Add(new DxfPair(2, layer));
                    standardLayerTable.Add(new DxfPair(70, "0"));
                    standardLayerTable.Add(new DxfPair(62, GetSrfLayerColor(layer).ToString(
                        CultureInfo.InvariantCulture)));
                    standardLayerTable.Add(new DxfPair(6, "CONTINUOUS"));
                }
                standardLayerTable.Add(new DxfPair(0, "ENDTAB"));
                pairs.RemoveRange(layerTableStart, layerTableEnd - layerTableStart + 1);
                pairs.InsertRange(layerTableStart, standardLayerTable);

                // Normalize every entity to an SRF layer and write its ACI color
                // explicitly. Some downstream R12 readers do not consistently
                // apply BYLAYER (256), so entity and layer colors are both set.
                List<DxfPair> normalizedPairs = new List<DxfPair>();
                bool inEntities = false;
                int pairIndex = 0;
                while (pairIndex < pairs.Count)
                {
                    DxfPair pair = pairs[pairIndex];

                    if (!inEntities && pair.Code == 0 &&
                        String.Equals(pair.Value, "SECTION", StringComparison.OrdinalIgnoreCase) &&
                        pairIndex + 1 < pairs.Count && pairs[pairIndex + 1].Code == 2 &&
                        String.Equals(pairs[pairIndex + 1].Value, "ENTITIES", StringComparison.OrdinalIgnoreCase))
                    {
                        normalizedPairs.Add(pair);
                        normalizedPairs.Add(pairs[pairIndex + 1]);
                        pairIndex += 2;
                        inEntities = true;
                        continue;
                    }

                    if (inEntities && pair.Code == 0 &&
                        String.Equals(pair.Value, "ENDSEC", StringComparison.OrdinalIgnoreCase))
                    {
                        normalizedPairs.Add(pair);
                        pairIndex++;
                        inEntities = false;
                        continue;
                    }

                    if (inEntities && pair.Code == 0)
                    {
                        int entityEnd = pairIndex + 1;
                        while (entityEnd < pairs.Count && pairs[entityEnd].Code != 0)
                            entityEnd++;

                        List<DxfPair> entityPairs = new List<DxfPair>();
                        bool hasLayer = false;
                        for (int j = pairIndex; j < entityEnd; j++)
                        {
                            DxfPair entityPair = pairs[j];
                            if (entityPair.Code == 62 || entityPair.Code == 420 ||
                                entityPair.Code == 430)
                                continue;

                            if (entityPair.Code == 8)
                            {
                                if (!hasLayer)
                                {
                                    string normalizedLayer = GetSrfLayerCategory(entityPair.Value);
                                    entityPairs.Add(new DxfPair(8, normalizedLayer));
                                    entityPairs.Add(new DxfPair(62,
                                        GetSrfLayerColor(normalizedLayer).ToString(
                                            CultureInfo.InvariantCulture)));
                                    hasLayer = true;
                                }
                                else
                                {
                                    entityPairs.Add(new DxfPair(8,
                                        GetSrfLayerCategory(entityPair.Value)));
                                }
                            }
                            else
                            {
                                entityPairs.Add(new DxfPair(entityPair.Code, entityPair.Value));
                            }
                        }

                        if (!hasLayer)
                        {
                            int insertAt = entityPairs.Count > 0 ? 1 : 0;
                            entityPairs.Insert(insertAt, new DxfPair(8, "CUT"));
                            entityPairs.Insert(insertAt + 1, new DxfPair(62,
                                GetSrfLayerColor("CUT").ToString(
                                    CultureInfo.InvariantCulture)));
                        }

                        normalizedPairs.AddRange(entityPairs);
                        pairIndex = entityEnd;
                        continue;
                    }

                    normalizedPairs.Add(pair);
                    pairIndex++;
                }
                pairs = normalizedPairs;

                using (StreamWriter writer = new StreamWriter(path, false, Encoding.ASCII))
                {
                    foreach (DxfPair pair in pairs)
                        WriteDxfPair(writer, pair.Code, pair.Value);
                }

                return true;
            }
            catch (Exception ex)
            {
                error = "تنظیم لایه‌ها و رنگ‌های DXF ناموفق بود: " + ex.Message;
                return false;
            }
        }

        private Dictionary<string, string> BuildR12LayerNameMap(
            HashSet<string> sourceNames)
        {
            Dictionary<string, string> map =
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> used =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            List<string> names = new List<string>(sourceNames);
            names.Sort(StringComparer.OrdinalIgnoreCase);

            if (!sourceNames.Contains("0"))
                names.Insert(0, "0");

            foreach (string sourceName in names)
            {
                string clean = SanitizeR12Name(sourceName);
                string candidate = clean;
                int suffix = 1;

                while (used.Contains(candidate))
                {
                    string suffixText = "_" + suffix.ToString(CultureInfo.InvariantCulture);
                    int maxLength = 31 - suffixText.Length;
                    if (maxLength < 1)
                        maxLength = 1;
                    string prefix = clean.Length > maxLength
                        ? clean.Substring(0, maxLength) : clean;
                    candidate = prefix + suffixText;
                    suffix++;
                }

                used.Add(candidate);
                map[sourceName] = candidate;
            }

            if (!map.ContainsKey("0"))
                map["0"] = "0";

            return map;
        }

        private string SanitizeR12Name(string sourceName)
        {
            if (String.IsNullOrEmpty(sourceName))
                return "LAYER";

            StringBuilder builder = new StringBuilder();
            for (int i = 0; i < sourceName.Length && builder.Length < 31; i++)
            {
                char c = sourceName[i];
                bool allowed =
                    (c >= 'A' && c <= 'Z') ||
                    (c >= 'a' && c <= 'z') ||
                    (c >= '0' && c <= '9') ||
                    c == '_' || c == '-';

                builder.Append(allowed ? Char.ToUpperInvariant(c) : '_');
            }

            string result = builder.ToString().Trim('_');
            return String.IsNullOrEmpty(result) ? "LAYER" : result;
        }

        private void WriteR12LinetypeTable(StreamWriter writer)
        {
            WriteR12TableStart(writer, "LTYPE", 4);
            WriteR12Linetype(writer, "BYBLOCK", false);
            WriteR12Linetype(writer, "BYLAYER", false);
            WriteR12Linetype(writer, "CONTINUOUS", false);
            WriteR12Linetype(writer, "HIDDEN", true);
            WriteDxfPair(writer, 0, "ENDTAB");
        }

        private void WriteR12Linetype(
            StreamWriter writer, string name, bool dashed)
        {
            WriteDxfPair(writer, 0, "LTYPE");
            WriteDxfPair(writer, 2, name);
            WriteDxfPair(writer, 70, "0");
            WriteDxfPair(writer, 3, dashed ? "Dashed line" : "Solid line");
            WriteDxfPair(writer, 72, "65");
            if (dashed)
            {
                WriteDxfPair(writer, 73, "2");
                WriteDxfPair(writer, 40, "0.375");
                WriteDxfPair(writer, 49, "0.25");
                WriteDxfPair(writer, 49, "-0.125");
            }
            else
            {
                WriteDxfPair(writer, 73, "0");
                WriteDxfPair(writer, 40, "0.0");
            }
        }

        private void WriteR12LayerTable(
            StreamWriter writer, Dictionary<string, string> layerMap)
        {
            List<string> layers = new List<string>(layerMap.Values);
            if (!layers.Contains("0"))
                layers.Add("0");
            layers = new List<string>(new HashSet<string>(layers,
                StringComparer.OrdinalIgnoreCase));
            layers.Sort(StringComparer.OrdinalIgnoreCase);

            WriteR12TableStart(writer, "LAYER", layers.Count);
            foreach (string layer in layers)
            {
                WriteDxfPair(writer, 0, "LAYER");
                WriteDxfPair(writer, 2, layer);
                WriteDxfPair(writer, 70, "0");
                WriteDxfPair(writer, 62, GetSrfLayerColor(layer).ToString(
                    CultureInfo.InvariantCulture));
                WriteDxfPair(writer, 6, "CONTINUOUS");
            }
            WriteDxfPair(writer, 0, "ENDTAB");
        }

        private void WriteR12StyleTable(StreamWriter writer)
        {
            WriteR12TableStart(writer, "STYLE", 1);
            WriteDxfPair(writer, 0, "STYLE");
            WriteDxfPair(writer, 2, "STANDARD");
            WriteDxfPair(writer, 70, "0");
            WriteDxfPair(writer, 40, "0.0");
            WriteDxfPair(writer, 41, "1.0");
            WriteDxfPair(writer, 50, "0.0");
            WriteDxfPair(writer, 71, "0");
            WriteDxfPair(writer, 42, "2.5");
            WriteDxfPair(writer, 3, "txt");
            WriteDxfPair(writer, 4, "");
            WriteDxfPair(writer, 0, "ENDTAB");
        }

        private void WriteR12AppIdTable(StreamWriter writer)
        {
            WriteR12TableStart(writer, "APPID", 1);
            WriteDxfPair(writer, 0, "APPID");
            WriteDxfPair(writer, 2, "ACAD");
            WriteDxfPair(writer, 70, "0");
            WriteDxfPair(writer, 0, "ENDTAB");
        }

        private string GetR12EntityValue(
            DxfEntity entity, int code, string defaultValue)
        {
            foreach (DxfPair pair in entity.Pairs)
            {
                if (pair.Code == code)
                    return pair.Value;
            }
            return defaultValue;
        }

        private string GetR12LayerName(
            Dictionary<string, string> layerMap, string sourceLayer)
        {
            string mapped;
            if (!String.IsNullOrEmpty(sourceLayer) &&
                layerMap.TryGetValue(sourceLayer, out mapped))
                return mapped;
            return GetSrfLayerCategory(sourceLayer);
        }

        private string GetR12LinetypeName(string sourceName)
        {
            if (String.IsNullOrEmpty(sourceName))
                return null;
            if (String.Equals(sourceName, "BYLAYER", StringComparison.OrdinalIgnoreCase))
                return "BYLAYER";
            if (String.Equals(sourceName, "BYBLOCK", StringComparison.OrdinalIgnoreCase))
                return "BYBLOCK";
            if (sourceName.IndexOf("HIDDEN", StringComparison.OrdinalIgnoreCase) >= 0 ||
                sourceName.IndexOf("DASH", StringComparison.OrdinalIgnoreCase) >= 0)
                return "HIDDEN";
            return "CONTINUOUS";
        }

        private bool IsR12UnsupportedPairCode(int code)
        {
            if (code == 5 || code == 105 || code == 100 ||
                code == 102 || code == 67)
                return true;

            // R2000+ handles, owner pointers, lineweight, plot styles,
            // layout metadata, true color and extended data are not needed for cutting geometry.
            if (code >= 330 && code <= 499)
                return true;
            if (code >= 1000 && code <= 1071)
                return true;

            return false;
        }

        private void WriteR12TransformedEntity(
            StreamWriter writer,
            DxfEntity entity,
            NestPlacement placement,
            Dictionary<string, string> layerMap)
        {
            if (String.Equals(entity.Type, "LWPOLYLINE",
                StringComparison.OrdinalIgnoreCase))
            {
                WriteR12LwPolyline(writer, entity, placement, layerMap);
                return;
            }

            List<DxfPair> pairs = new List<DxfPair>();
            foreach (DxfPair pair in entity.Pairs)
                pairs.Add(new DxfPair(pair.Code, pair.Value));

            // POLYLINE header's 10/20 pair is a dummy origin; its real points are VERTEX records.
            if (!String.Equals(entity.Type, "POLYLINE", StringComparison.OrdinalIgnoreCase))
            {
                for (int xCode = 10; xCode <= 18; xCode++)
                    TransformCoordinatePairs(pairs, xCode, xCode + 10, placement, false);
            }

            if (placement.Rotated90 &&
                String.Equals(entity.Type, "ARC", StringComparison.OrdinalIgnoreCase))
            {
                for (int i = 0; i < pairs.Count; i++)
                {
                    if (pairs[i].Code == 50 || pairs[i].Code == 51)
                    {
                        double angle;
                        if (Double.TryParse(pairs[i].Value, NumberStyles.Float,
                            CultureInfo.InvariantCulture, out angle))
                            pairs[i].Value = FormatDxfNumber(NormalizeAngle360(angle + 90.0));
                    }
                }
            }

            string sourceLayer = GetR12EntityValue(entity, 8, "0");
            string outputLayer = GetR12LayerName(layerMap, sourceLayer);
            string outputColor = GetSrfLayerColor(outputLayer).ToString(
                CultureInfo.InvariantCulture);

            WriteDxfPair(writer, 0, entity.Type);
            // Write the ACI color directly on every entity as well as on its
            // layer record. This is deliberately explicit because some older
            // R12 importers/CAD configurations do not honor BYLAYER consistently.
            WriteDxfPair(writer, 8, outputLayer);
            WriteDxfPair(writer, 62, outputColor);

            foreach (DxfPair pair in pairs)
            {
                if (pair.Code == 0 || pair.Code == 8 || pair.Code == 62 ||
                    pair.Code == 420 || pair.Code == 430 ||
                    IsR12UnsupportedPairCode(pair.Code))
                    continue;

                if (pair.Code == 6)
                {
                    string ltype = GetR12LinetypeName(pair.Value);
                    if (!String.IsNullOrEmpty(ltype))
                        WriteDxfPair(writer, 6, ltype);
                }
                else
                    WriteDxfPair(writer, pair.Code, pair.Value);
            }
        }

        private void WriteR12LwPolyline(
            StreamWriter writer,
            DxfEntity entity,
            NestPlacement placement,
            Dictionary<string, string> layerMap)
        {
            List<DxfPair> pairs = new List<DxfPair>();
            foreach (DxfPair pair in entity.Pairs)
                pairs.Add(new DxfPair(pair.Code, pair.Value));

            TransformCoordinatePairs(pairs, 10, 20, placement, false);

            List<double> xs = new List<double>();
            List<double> ys = new List<double>();
            List<double> widthsStart = new List<double>();
            List<double> widthsEnd = new List<double>();
            double elevation = 0.0;
            double constantWidth = 0.0;
            int flags = 0;

            foreach (DxfPair pair in pairs)
            {
                double value;
                if (pair.Code == 10 && Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
                    xs.Add(value);
                else if (pair.Code == 20 && Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
                    ys.Add(value);
                else if (pair.Code == 38 && Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
                    elevation = value;
                else if (pair.Code == 40 && Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
                    widthsStart.Add(value);
                else if (pair.Code == 41 && Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
                    widthsEnd.Add(value);
                else if (pair.Code == 43 && Double.TryParse(pair.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value))
                    constantWidth = value;
                else if (pair.Code == 70)
                    Int32.TryParse(pair.Value, NumberStyles.Integer,
                        CultureInfo.InvariantCulture, out flags);
            }

            if (xs.Count < 2 || xs.Count != ys.Count)
                throw new InvalidDataException(
                    "LWPOLYLINE دارای تعداد مختصات X/Y ناسازگار است.");

            string sourceLayer = GetR12EntityValue(entity, 8, "0");
            string layerName = GetR12LayerName(layerMap, sourceLayer);
            string entityColor = GetSrfLayerColor(layerName).ToString(
                CultureInfo.InvariantCulture);
            string lineType = GetR12LinetypeName(
                GetR12EntityValue(entity, 6, ""));

            // R12 classic POLYLINE header.
            WriteDxfPair(writer, 0, "POLYLINE");
            WriteDxfPair(writer, 8, layerName);
            WriteDxfPair(writer, 62, entityColor);
            if (!String.IsNullOrEmpty(lineType))
                WriteDxfPair(writer, 6, lineType);

            foreach (DxfPair pair in entity.Pairs)
            {
                if (pair.Code == 48 || pair.Code == 39)
                    WriteDxfPair(writer, pair.Code, pair.Value);
            }

            WriteDxfPair(writer, 66, "1");
            WriteDxfPair(writer, 70, (flags & 129).ToString(CultureInfo.InvariantCulture));
            WriteDxfPair(writer, 10, "0.0");
            WriteDxfPair(writer, 20, "0.0");
            WriteDxfPair(writer, 30, FormatDxfNumber(elevation));

            for (int i = 0; i < xs.Count; i++)
            {
                WriteDxfPair(writer, 0, "VERTEX");
                WriteDxfPair(writer, 8, layerName);
                WriteDxfPair(writer, 62, entityColor);
                WriteDxfPair(writer, 10, FormatDxfNumber(xs[i]));
                WriteDxfPair(writer, 20, FormatDxfNumber(ys[i]));
                // For a 2D POLYLINE, elevation belongs to the POLYLINE header.
                // Each VERTEX keeps Z=0, as required by the classic R12 structure.
                WriteDxfPair(writer, 30, "0.0");
                WriteDxfPair(writer, 70, "0");

                if (i < widthsStart.Count)
                    WriteDxfPair(writer, 40, FormatDxfNumber(widthsStart[i]));
                else if (constantWidth != 0.0)
                    WriteDxfPair(writer, 40, FormatDxfNumber(constantWidth));

                if (i < widthsEnd.Count)
                    WriteDxfPair(writer, 41, FormatDxfNumber(widthsEnd[i]));
                else if (constantWidth != 0.0)
                    WriteDxfPair(writer, 41, FormatDxfNumber(constantWidth));
            }

            WriteDxfPair(writer, 0, "SEQEND");
            WriteDxfPair(writer, 8, layerName);
            WriteDxfPair(writer, 62, entityColor);
        }

        private void TransformCoordinatePairs(
            List<DxfPair> pairs,
            int xCode,
            int yCode,
            NestPlacement placement,
            bool vectorOnly)
        {
            List<int> xIndexes = new List<int>();
            List<int> yIndexes = new List<int>();

            for (int i = 0; i < pairs.Count; i++)
            {
                if (pairs[i].Code == xCode)
                    xIndexes.Add(i);
                else if (pairs[i].Code == yCode)
                    yIndexes.Add(i);
            }

            int count = Math.Min(xIndexes.Count, yIndexes.Count);
            for (int i = 0; i < count; i++)
            {
                double x;
                double y;
                if (!Double.TryParse(pairs[xIndexes[i]].Value,
                    NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                    !Double.TryParse(pairs[yIndexes[i]].Value,
                    NumberStyles.Float, CultureInfo.InvariantCulture, out y))
                    continue;

                double newX;
                double newY;

                if (placement.Rotated90)
                {
                    if (vectorOnly)
                    {
                        newX = -y;
                        newY = x;
                    }
                    else
                    {
                        newX = placement.X + (placement.Item.Part.MaxY - y);
                        newY = placement.Y + (x - placement.Item.Part.MinX);
                    }
                }
                else
                {
                    if (vectorOnly)
                    {
                        newX = x;
                        newY = y;
                    }
                    else
                    {
                        newX = placement.X + (x - placement.Item.Part.MinX);
                        newY = placement.Y + (y - placement.Item.Part.MinY);
                    }
                }

                pairs[xIndexes[i]].Value = FormatDxfNumber(newX);
                pairs[yIndexes[i]].Value = FormatDxfNumber(newY);
            }
        }

        private void WriteDxfPair(StreamWriter writer, int code, string value)
        {
            writer.WriteLine(code.ToString(CultureInfo.InvariantCulture).PadLeft(3));
            writer.WriteLine(value == null ? "" : value);
        }

        private string FormatDxfNumber(double value)
        {
            return value.ToString("0.##########", CultureInfo.InvariantCulture);
        }

        // --------------- END SRF NESTING MODULE ---------------

    }
}
