using System.Collections.Generic;
using UnityEngine;
using System.IO;
using System.Text;

public class IRSAngleCalculator : MonoBehaviour
{
    [Header("Setup")]
    [SerializeField] private bool calculateOnStart = false;
    [SerializeField] private string outputFolderName = "IRSTEST";
    [SerializeField] private float reflectionAngleTolerance = 5f; // 반사 오차 허용 각도 (도)

    [Header("Gaussian Beam Parameters")]
    [SerializeField] private float wavelength = 850e-9f; // 파장 (850nm in meters)
    [SerializeField] private float beamWaist = 0.001f;   // 빔 웨이스트 반경 (1mm)
    [SerializeField] private float beamPower = 0.001f;   // 빔 파워 (1mW)

    [Header("Height Sweep")]
    [Tooltip("여러 IRS 높이를 한 번에 돌리고 싶으면 체크하고, IRS_3/IRS_board의 world Y 좌표 리스트를 입력하세요.")]
    [SerializeField] private bool sweepIrsHeights = false;

    [Tooltip("IRS_3/IRS_board의 목표 world-space Y 높이 값들 (예: 5.85, 6.85, 7.85 등)")]
    [SerializeField] private float[] targetBoardHeights;

    // 전체 CSV 헤더 (TX/RX/IRS까지 포함)
    private const string CsvHeader =
        "TX_Rack_ID,RX_Rack_ID,IRS_ID," +
        "Incident_Angle_Deg,Reflection_Angle_Deg,Reflection_Error_Deg,Steering_Angle_Deg,Specular_Status," +
        "Distance_TX_IRS_m,Distance_IRS_RX_m,Total_Distance_m," +
        "Beam_Radius_at_IRS_mm,Beam_Radius_at_RX_mm,Divergence_Angle_mrad," +
        "Intensity_at_IRS_W_m2,Intensity_at_RX_W_m2";

    private List<GameObject> transceivers = new List<GameObject>();
    private List<GameObject> panels = new List<GameObject>();

    // (TX, RX) 쌍별로 최소 steering angle 경로 저장
    // key: TX_Rack_ID -> (key: RX_Rack_ID -> BestPathRecord)
    private Dictionary<int, Dictionary<int, BestPathRecord>> bestPathByTxRx
        = new Dictionary<int, Dictionary<int, BestPathRecord>>();

    private void Start()
    {
        if (calculateOnStart)
        {
            CollectTransceiversAndPanels();
            GenerateAllCSVFiles();
        }
    }

    [ContextMenu("Calculate IRS Angles and Generate CSVs (All + MinSteering + Stats + HeightSummary)")]
    public void GenerateAllCSVFiles()
    {
        Debug.Log("=== Starting IRS Angle Calculation ===");

        try
        {
            CollectTransceiversAndPanels();

            if (transceivers.Count < 100)
            {
                Debug.LogError($"Not enough transceivers! Found: {transceivers.Count}, Need: 100");
                return;
            }

            if (panels.Count < 100)
            {
                Debug.LogError($"Not enough panels! Found: {panels.Count}, Need: 100");
                return;
            }

            // Null 체크
            for (int i = 0; i < 100; i++)
            {
                if (transceivers[i] == null)
                {
                    Debug.LogError($"Transceiver #{i + 1} is null!");
                    return;
                }
                if (panels[i] == null)
                {
                    Debug.LogError($"Panel #{i + 1} is null!");
                    return;
                }
            }

            // 루트 출력 폴더 (Assets/IRSTEST)
            string rootFolderPath = Path.Combine(Application.dataPath, outputFolderName);
            if (!Directory.Exists(rootFolderPath))
            {
                Directory.CreateDirectory(rootFolderPath);
                Debug.Log($"Created root folder: {rootFolderPath}");
            }

            // IRS 루트와 보드 찾기
            GameObject irsRoot = GameObject.Find("IRS_3");
            if (irsRoot == null)
            {
                Debug.LogError("IRS_3 root object not found!");
                return;
            }

            GameObject irsBoard = GameObject.Find("IRS_3/IRS_board");
            if (irsBoard == null)
            {
                Debug.LogError("IRS_3/IRS_board not found!");
                return;
            }

            Vector3 originalIRSPos = irsRoot.transform.position;
            float baseBoardY = irsBoard.transform.position.y;  // 기준 천장 높이

            // 높이별 요약을 모을 리스트
            List<HeightSummary> heightSummaries = new List<HeightSummary>();

            if (sweepIrsHeights && targetBoardHeights != null && targetBoardHeights.Length > 0)
            {
                // 여러 높이를 한 번에 sweep
                foreach (float targetH in targetBoardHeights)
                {
                    float deltaY = targetH - baseBoardY;

                    // IRS_3 루트를 통째로 평행이동 → 보드 높이가 targetH가 되도록
                    irsRoot.transform.position = originalIRSPos + new Vector3(0f, deltaY, 0f);

                    string tag = $"H_{targetH:F2}m".Replace('.', '_');
                    string folder = Path.Combine(rootFolderPath, tag);
                    if (!Directory.Exists(folder))
                        Directory.CreateDirectory(folder);

                    Debug.Log($"[{tag}] IRS board height = {targetH:F3} m");
                    HeightSummary summary = RunSingleHeight(folder, tag, targetH);
                    heightSummaries.Add(summary);
                }

                // 원래 위치로 복구
                irsRoot.transform.position = originalIRSPos;
            }
            else
            {
                // sweep 사용 안 하면: 현재 높이로 한 번만 계산
                float currentBoardY = irsBoard.transform.position.y;
                string tag = $"H_{currentBoardY:F2}m".Replace('.', '_');

                Debug.Log($"[{tag}] IRS board current height = {currentBoardY:F3} m");
                HeightSummary summary = RunSingleHeight(rootFolderPath, tag, currentBoardY);
                heightSummaries.Add(summary);
            }

            // 높이별 요약 CSV 생성
            WriteHeightSummaryCsv(rootFolderPath, heightSummaries);

#if UNITY_EDITOR
            UnityEditor.AssetDatabase.Refresh();
#endif

            Debug.Log("=== All CSV Generation Finished ===");
        }
        catch (System.Exception ex)
        {
            Debug.LogError($"!!! ERROR during CSV generation !!!");
            Debug.LogError($"Exception: {ex.Message}");
            Debug.LogError($"Stack Trace: {ex.StackTrace}");
        }
    }

    /// <summary>
    /// 현재 장면 상태(IRS 위치 포함)에 대해
    ///  - IRS_All_Paths.csv
    ///  - IRS_MinSteering_Paths.csv
    ///  - IRS_MinSteering_Stats.csv
    /// 를 outputFolderPath 아래에 생성하고,
    /// 최종 HeightSummary(Threshold 비율 + 평균 거리)를 반환
    /// </summary>
    private HeightSummary RunSingleHeight(string outputFolderPath, string labelForLogs, float boardHeight)
    {
        string allFilePath = Path.Combine(outputFolderPath, "IRS_All_Paths.csv");
        string minFilePath = Path.Combine(outputFolderPath, "IRS_MinSteering_Paths.csv");
        string statsFilePath = Path.Combine(outputFolderPath, "IRS_MinSteering_Stats.csv");

        int totalCombinations = 0;

        // 이 높이에 대한 전체 시스템 통계
        float globalMinSteering = float.MaxValue;
        float globalMaxSteering = 0f;
        int globalSpecularCount = 0;
        int globalSteeringCount = 0;

        bestPathByTxRx.Clear();

        // 1) 전체 경로 CSV 및 bestPathByTxRx 구축
        using (var writer = new StreamWriter(allFilePath, false, Encoding.UTF8))
        {
            writer.WriteLine(CsvHeader); // 헤더

            for (int txIndex = 0; txIndex < 100; txIndex++)
            {
                GameObject txRack = transceivers[txIndex];

                for (int irsIndex = 0; irsIndex < 100; irsIndex++)
                {
                    IRSSummary summary = GenerateCSVForIRS(txIndex, irsIndex, txRack, writer);
                    totalCombinations++;

                    globalMinSteering = Mathf.Min(globalMinSteering, summary.minSteeringAngle);
                    globalMaxSteering = Mathf.Max(globalMaxSteering, summary.maxSteeringAngle);
                    globalSpecularCount += summary.specularCount;
                    globalSteeringCount += summary.steeringCount;

                    if (totalCombinations % 50 == 0)
                    {
                        Debug.Log(
                            $"[{labelForLogs}] Progress: {totalCombinations}/10000 TX-IRS pairs processed... " +
                            $"(Min: {globalMinSteering:F2}°, Max: {globalMaxSteering:F2}°)"
                        );
                    }
                }

                if ((txIndex + 1) % 10 == 0)
                {
                    Debug.Log($"[{labelForLogs}] Completed TX {txIndex + 1}/100 ({(txIndex + 1) * 100} TX-IRS pairs)");
                }
            }
        }

        // 2) 최소 steering angle 경로만 모은 CSV 생성 + 3) 통계 계산 + 평균 거리 계산
        int totalMinLinks = 0;
        int countLe15 = 0;
        int countLe20 = 0;
        int countLe25 = 0;
        double sumDistance = 0.0; // Total_Distance_m 합계

        using (var writerMin = new StreamWriter(minFilePath, false, Encoding.UTF8))
        {
            writerMin.WriteLine(CsvHeader);

            for (int txId = 1; txId <= 100; txId++)
            {
                if (!bestPathByTxRx.TryGetValue(txId, out var rxDict))
                    continue;

                for (int rxId = 1; rxId <= 100; rxId++)
                {
                    if (rxId == txId)
                        continue;

                    if (!rxDict.TryGetValue(rxId, out var rec))
                        continue;

                    writerMin.WriteLine(
                        $"{rec.txRackId},{rec.rxRackId},{rec.irsId}," +
                        $"{rec.incidentAngle:F2},{rec.reflectionAngle:F2}," +
                        $"{rec.reflectionError:F2},{rec.steeringAngle:F2},{rec.specularStatus}," +
                        $"{rec.distanceTxToIRS:F3},{rec.distanceIRSToRX:F3},{rec.totalDistance:F3}," +
                        $"{rec.beamRadiusAtIRS:F3},{rec.beamRadiusAtRX:F3},{rec.divergenceAngle:F3}," +
                        $"{rec.intensityAtIRS:F2},{rec.intensityAtRX:F2}"
                    );

                    totalMinLinks++;
                    float angle = rec.steeringAngle;

                    if (angle <= 15f) countLe15++;
                    if (angle <= 20f) countLe20++;
                    if (angle <= 25f) countLe25++;

                    sumDistance += rec.totalDistance;
                }
            }
        }

        float ratioLe15 = 0f, ratioLe20 = 0f, ratioLe25 = 0f;
        float avgDistance = 0f;

        using (var writerStats = new StreamWriter(statsFilePath, false, Encoding.UTF8))
        {
            writerStats.WriteLine("Threshold_Deg,Count,Percentage");

            if (totalMinLinks > 0)
            {
                ratioLe15 = (float)countLe15 / totalMinLinks * 100f;
                ratioLe20 = (float)countLe20 / totalMinLinks * 100f;
                ratioLe25 = (float)countLe25 / totalMinLinks * 100f;
                avgDistance = (float)(sumDistance / totalMinLinks);

                writerStats.WriteLine($"15,{countLe15},{ratioLe15:F2}");
                writerStats.WriteLine($"20,{countLe20},{ratioLe20:F2}");
                writerStats.WriteLine($"25,{countLe25},{ratioLe25:F2}");

                Debug.Log("");
                Debug.Log($"[{labelForLogs}] === MIN STEERING ANGLE STATS (per TX-RX best IRS) ===");
                Debug.Log($"[{labelForLogs}] Total TX-RX Links (with best IRS): {totalMinLinks:N0}");
                Debug.Log($"[{labelForLogs}]   - <= 15 deg : {countLe15:N0} ({ratioLe15:F2}%)");
                Debug.Log($"[{labelForLogs}]   - <= 20 deg : {countLe20:N0} ({ratioLe20:F2}%)");
                Debug.Log($"[{labelForLogs}]   - <= 25 deg : {countLe25:N0} ({ratioLe25:F2}%)");
                Debug.Log($"[{labelForLogs}] Avg Total Distance: {avgDistance:F6} m");
                Debug.Log($"[{labelForLogs}] Stats CSV saved to: {statsFilePath}");
                Debug.Log($"[{labelForLogs}] ===============================================");
                Debug.Log("");
            }
            else
            {
                writerStats.WriteLine("15,0,0.00");
                writerStats.WriteLine("20,0,0.00");
                writerStats.WriteLine("25,0,0.00");
            }
        }

        // 이 높이에 대한 전체 시스템 통계 출력
        int totalPaths = 100 * 100 * 99; // 100 TX × 100 IRS × 99 RX = 990,000 paths
        float specularPercentage = (float)globalSpecularCount / totalPaths * 100f;

        Debug.Log($"[{labelForLogs}] ========================================");
        Debug.Log($"[{labelForLogs}] ENTIRE SYSTEM STEERING STATS (this height)");
        Debug.Log($"[{labelForLogs}] ========================================");
        Debug.Log($"[{labelForLogs}] Total Paths Analyzed: {totalPaths:N0}");
        Debug.Log($"[{labelForLogs}]   - Specular Paths: {globalSpecularCount:N0} ({specularPercentage:F2}%)");
        Debug.Log($"[{labelForLogs}]   - Steering Required: {globalSteeringCount:N0} ({100f - specularPercentage:F2}%)");
        Debug.Log($"[{labelForLogs}] Steering Angle Range:");
        Debug.Log($"[{labelForLogs}]   - MIN Steering: {globalMinSteering:F3}° (best case)");
        Debug.Log($"[{labelForLogs}]   - MAX Steering: {globalMaxSteering:F3}° (worst case)");
        Debug.Log($"[{labelForLogs}] Gaussian Beam Parameters:");
        Debug.Log($"[{labelForLogs}]   - Wavelength: {wavelength * 1e9:F0}nm");
        Debug.Log($"[{labelForLogs}]   - Beam Waist: {beamWaist * 1000:F2}mm");
        Debug.Log($"[{labelForLogs}]   - Beam Power: {beamPower * 1000:F2}mW");
        Debug.Log($"[{labelForLogs}]   - Rayleigh Range: {GaussianBeamCalculator.CalculateRayleighRange(beamWaist, wavelength):F3}m");
        Debug.Log($"[{labelForLogs}]   - Divergence: {GaussianBeamCalculator.CalculateDivergenceAngle(wavelength, beamWaist) * 1000:F3}mrad");
        Debug.Log($"[{labelForLogs}] ========================================");

        // HeightSummary 만들어서 반환
        HeightSummary heightSummary = new HeightSummary
        {
            height = boardHeight,
            threshold15 = ratioLe15,
            threshold20 = ratioLe20,
            threshold25 = ratioLe25,
            avgDistance = avgDistance
        };

        return heightSummary;
    }

    /// <summary>
    /// HeightSummary 리스트로 최종 요약 CSV 생성
    /// (Height, Threshold_Deg 15, Threshold_Deg 20, Threshold_Deg 25, Distance)
    /// </summary>
    private void WriteHeightSummaryCsv(string rootFolderPath, List<HeightSummary> summaries)
    {
        if (summaries == null || summaries.Count == 0)
            return;

        // 높이 기준 오름차순 정렬
        summaries.Sort((a, b) => a.height.CompareTo(b.height));

        string summaryPath = Path.Combine(rootFolderPath, "IRS_HeightSummary.csv");
        using (var writer = new StreamWriter(summaryPath, false, Encoding.UTF8))
        {
            writer.WriteLine("Height,Threshold_Deg 15,Threshold_Deg 20,Threshold_Deg 25,Distance");

            foreach (var s in summaries)
            {
                writer.WriteLine(
                    $"{s.height:F2}," +
                    $"{s.threshold15:F2}," +
                    $"{s.threshold20:F2}," +
                    $"{s.threshold25:F2}," +
                    $"{s.avgDistance:F8}"
                );
            }
        }

        Debug.Log($"Height summary CSV saved to: {summaryPath}");
    }

    private void CollectTransceiversAndPanels()
    {
        transceivers.Clear();
        panels.Clear();

        // Racks_3에서 트랜시버 수집
        GameObject racks3 = GameObject.Find("Racks_3");
        if (racks3 == null)
        {
            Debug.LogError("Racks_3 not found!");
            return;
        }

        foreach (Transform child in racks3.transform)
        {
            if (child.name.Length > 0 && child.name[0] == 'r')
            {
                Transform transceiver = child.Find("Transceiver");
                if (transceiver != null)
                {
                    transceivers.Add(transceiver.gameObject);
                }
            }
        }

        // IRS_3/Panels에서 패널 수집
        GameObject irs3Panels = GameObject.Find("IRS_3/Panels");
        if (irs3Panels == null)
        {
            Debug.LogError("IRS_3/Panels not found!");
            return;
        }

        foreach (Transform child in irs3Panels.transform)
        {
            panels.Add(child.gameObject);
        }

        Debug.Log($"Collected {transceivers.Count} transceivers and {panels.Count} panels");
    }

    /// <summary>
    /// 한 TX–IRS 조합에 대해 RX 99개 경로를 계산해서,
    /// 1) 전체 CSV writer에 바로 쓰고
    /// 2) (TX,RX) 쌍별 최소 steering angle 갱신
    /// </summary>
    private IRSSummary GenerateCSVForIRS(
        int txIndex,
        int irsIndex,
        GameObject txRack,
        StreamWriter writer)
    {
        GameObject irsPanel = panels[irsIndex];
        Vector3 txPosition = txRack.transform.position;

        int specularCount = 0;
        int steeringCount = 0;
        float maxSteeringAngle = 0f;
        float minSteeringAngle = float.MaxValue;
        float totalSteeringAngle = 0f;

        float totalBeamRadiusAtIRS = 0f;
        float totalBeamRadiusAtRX = 0f;
        float totalIntensityAtIRS = 0f;
        float totalIntensityAtRX = 0f;

        float rayleighRange = GaussianBeamCalculator.CalculateRayleighRange(beamWaist, wavelength);
        float divergenceAngle = GaussianBeamCalculator.CalculateDivergenceAngle(wavelength, beamWaist) * 1000f; // mrad

        int txId = txIndex + 1;

        // RX Rack 1~100 (TX 자기 자신 제외)
        for (int rxIndex = 0; rxIndex < 100; rxIndex++)
        {
            if (rxIndex == txIndex)
                continue;

            int rxId = rxIndex + 1;

            GameObject rxRack = transceivers[rxIndex];
            Vector3 rxPosition = rxRack.transform.position;

            ReflectionValidation validation = IRSReflectionValidator.ValidateReflectionPath(
                txPosition, irsPanel, rxPosition, null, reflectionAngleTolerance);

            float beamRadiusAtIRS = GaussianBeamCalculator.CalculateBeamRadius(
                beamWaist, rayleighRange, validation.distanceTxToIRS) * 1000f; // mm

            float intensityAtIRS = GaussianBeamCalculator.CalculateIntensityAtPoint(
                irsPanel.transform.position,
                txPosition,
                (irsPanel.transform.position - txPosition).normalized,
                beamWaist, rayleighRange, validation.distanceTxToIRS, beamPower
            );

            float totalPropagationDistance = validation.totalDistance;
            float beamRadiusAtRX = GaussianBeamCalculator.CalculateBeamRadius(
                beamWaist, rayleighRange, totalPropagationDistance) * 1000f; // mm

            float intensityAtRX = intensityAtIRS * Mathf.Pow(beamRadiusAtIRS / beamRadiusAtRX, 2);

            string specularStatus = validation.isPerfectSpecular ? "O" : "X";
            int irsId = irsIndex + 1;

            writer.WriteLine(
                $"{txId},{rxId},{irsId}," +
                $"{validation.incidentAngle:F2},{validation.reflectionAngle:F2}," +
                $"{validation.reflectionError:F2},{validation.steeringAngle:F2},{specularStatus}," +
                $"{validation.distanceTxToIRS:F3},{validation.distanceIRSToRX:F3},{validation.totalDistance:F3}," +
                $"{beamRadiusAtIRS:F3},{beamRadiusAtRX:F3},{divergenceAngle:F3}," +
                $"{intensityAtIRS:F2},{intensityAtRX:F2}"
            );

            UpdateBestPath(
                txId, rxId,
                irsId,
                validation,
                specularStatus,
                beamRadiusAtIRS,
                beamRadiusAtRX,
                divergenceAngle,
                intensityAtIRS,
                intensityAtRX
            );

            if (validation.isPerfectSpecular)
                specularCount++;
            else
                steeringCount++;

            totalSteeringAngle += validation.steeringAngle;
            maxSteeringAngle = Mathf.Max(maxSteeringAngle, validation.steeringAngle);
            minSteeringAngle = Mathf.Min(minSteeringAngle, validation.steeringAngle);

            totalBeamRadiusAtIRS += beamRadiusAtIRS;
            totalBeamRadiusAtRX += beamRadiusAtRX;
            totalIntensityAtIRS += intensityAtIRS;
            totalIntensityAtRX += intensityAtRX;
        }

        IRSSummary summary = new IRSSummary
        {
            irsID = irsIndex + 1,
            totalPaths = 99,
            specularCount = specularCount,
            steeringCount = steeringCount,
            maxSteeringAngle = maxSteeringAngle,
            minSteeringAngle = minSteeringAngle,
            avgSteeringAngle = totalSteeringAngle / 99f,
            avgBeamRadiusAtIRS = totalBeamRadiusAtIRS / 99f,
            avgBeamRadiusAtRX = totalBeamRadiusAtRX / 99f,
            avgIntensityAtIRS = totalIntensityAtIRS / 99f,
            avgIntensityAtRX = totalIntensityAtRX / 99f
        };

        return summary;
    }

    /// <summary>
    /// (TX_Rack_ID, RX_Rack_ID) 쌍별로 steering angle이 최소인 경로만 보관
    /// </summary>
    private void UpdateBestPath(
        int txId,
        int rxId,
        int irsId,
        ReflectionValidation validation,
        string specularStatus,
        float beamRadiusAtIRS,
        float beamRadiusAtRX,
        float divergenceAngle,
        float intensityAtIRS,
        float intensityAtRX)
    {
        if (!bestPathByTxRx.TryGetValue(txId, out var rxDict))
        {
            rxDict = new Dictionary<int, BestPathRecord>();
            bestPathByTxRx[txId] = rxDict;
        }

        if (rxDict.TryGetValue(rxId, out var current))
        {
            if (validation.steeringAngle >= current.steeringAngle)
                return; // 기존 것이 더 좋으면 유지
        }

        BestPathRecord rec = new BestPathRecord
        {
            txRackId = txId,
            rxRackId = rxId,
            irsId = irsId,
            incidentAngle = validation.incidentAngle,
            reflectionAngle = validation.reflectionAngle,
            reflectionError = validation.reflectionError,
            steeringAngle = validation.steeringAngle,
            specularStatus = specularStatus,
            distanceTxToIRS = validation.distanceTxToIRS,
            distanceIRSToRX = validation.distanceIRSToRX,
            totalDistance = validation.totalDistance,
            beamRadiusAtIRS = beamRadiusAtIRS,
            beamRadiusAtRX = beamRadiusAtRX,
            divergenceAngle = divergenceAngle,
            intensityAtIRS = intensityAtIRS,
            intensityAtRX = intensityAtRX
        };

        rxDict[rxId] = rec;
    }
}

/// <summary>
/// IRS 통계 요약 정보
/// </summary>
public struct IRSSummary
{
    public int irsID;                   // IRS 번호
    public int totalPaths;              // 총 RX 경로 수
    public int specularCount;           // 정반사 가능 경로 수
    public int steeringCount;           // 조향 필요 경로 수
    public float maxSteeringAngle;      // 최대 조향 각도 (worst case)
    public float minSteeringAngle;      // 최소 조향 각도 (best case)
    public float avgSteeringAngle;      // 평균 조향 각도
    public float avgBeamRadiusAtIRS;    // IRS에서 평균 빔 반경 (mm)
    public float avgBeamRadiusAtRX;     // RX에서 평균 빔 반경 (mm)
    public float avgIntensityAtIRS;     // IRS에서 평균 강도 (W/m²)
    public float avgIntensityAtRX;      // RX에서 평균 강도 (W/m²)
}

/// <summary>
/// (TX, RX) 쌍별 최소 steering angle 경로 저장용
/// </summary>
public struct BestPathRecord
{
    public int txRackId;
    public int rxRackId;
    public int irsId;

    public float incidentAngle;
    public float reflectionAngle;
    public float reflectionError;
    public float steeringAngle;
    public string specularStatus;

    public float distanceTxToIRS;
    public float distanceIRSToRX;
    public float totalDistance;

    public float beamRadiusAtIRS;
    public float beamRadiusAtRX;
    public float divergenceAngle;
    public float intensityAtIRS;
    public float intensityAtRX;
}

/// <summary>
/// 높이별 요약 결과 (최종 HeightSummary CSV용)
/// </summary>
public struct HeightSummary
{
    public float height;        // IRS_3/IRS_board world Y
    public float threshold15;   // <=15° 비율 (%)
    public float threshold20;   // <=20° 비율 (%)
    public float threshold25;   // <=25° 비율 (%)
    public float avgDistance;   // IRS_MinSteering_Paths의 Total_Distance_m 평균
}
