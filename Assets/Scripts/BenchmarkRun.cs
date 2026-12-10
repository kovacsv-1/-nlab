using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Unity.Profiling;
using UnityEngine;

// Runs every station with GJK on and off. Writes timings, profiler totals and
// per-tick drift or collision corrections to BenchmarkResults.txt, then restores the player.
[DefaultExecutionOrder(-200)]
public class BenchmarkRun : MonoBehaviour
{
    public enum Station
    {
        Stand,
        Wall,
        Slope,
        Stuck
    }

    public PlayerMovement movement;
    public InputHandling input;
    public CameraController cameraController;

    static readonly Station[] stations =
    {
        Station.Stand,
        Station.Wall,
        Station.Slope,
        Station.Stuck
    };

    static readonly string[] markerNames =
    {
        "PlayerMovement.FixedUpdate",
        "PlayerMovement.SweptTrace",
        "PlayerMovement.GroundCheck",
        "PlayerMovement.UnsweptTrace",
        "PlayerMovement.GetUnstuck",
        "SweptTraces.GJKPointInside",
        "SweptTraces.GJKSweptIntersects",
        "GJKClosest.GJKShapeCast",
        "GJKClosest.Distance",
        "GJKClosest.ComputeMTV"
    };

    const float DriftEpsilon = 0.01f;
    const float ClipEpsilon = 0.05f;

    struct MarkerStat
    {
        public string name;
        public ProfilerRecorder recorder;
        public long totalNs;
        public long calls;
        public long maxFrameNs;
    }

    MarkerStat[] markers;
    readonly List<ProfilerRecorderSample> profilerSamples = new List<ProfilerRecorderSample>(8);
    readonly List<string> details = new List<string>(256);

    int runIndex;
    int tick;
    bool suiteDone;
    bool requestJump;
    StreamWriter writer;
    Stopwatch runClock;

    Station station;
    bool useGjk;
    Vector3 runStart;

    int sampledTicks;
    double fixedSumMs;
    double fixedMaxMs;
    double collisionSumMs;
    double collisionMaxMs;
    double clipSum;
    double clipMax;
    int clipTicks;
    double unstuckSum;
    int groundFlips;
    float maxAbsX;
    float maxAbsDy;

    Vector3 savedPosition;
    Quaternion savedRotation;
    bool savedUseGjk;
    bool savedInputEnabled;
    bool savedCameraEnabled;
    float savedPitch;
    float savedYaw;
    Vector3 savedCameraPosition;
    Quaternion savedCameraRotation;

    void Start()
    {
        if (movement == null)
            movement = GetComponent<PlayerMovement>();
        if (input == null)
            input = GetComponent<InputHandling>();
        if (cameraController == null)
            cameraController = GetComponentInChildren<CameraController>();

        savedPosition = transform.position;
        savedRotation = transform.rotation;
        savedUseGjk = movement.useGjk;
        savedInputEnabled = input == null || input.enabled;
        savedCameraEnabled = cameraController == null || cameraController.enabled;
        if (cameraController != null)
        {
            savedPitch = cameraController.xRotation;
            savedYaw = cameraController.yRotation;
            savedCameraPosition = cameraController.transform.position;
            savedCameraRotation = cameraController.transform.rotation;
            cameraController.xRotation = 0f;
            cameraController.yRotation = 0f;
            cameraController.enabled = false;
        }
        if (input != null)
            input.enabled = false;

        markers = new MarkerStat[markerNames.Length];
        var options = ProfilerRecorderOptions.SumAllSamplesInFrame | ProfilerRecorderOptions.CollectOnlyOnCurrentThread;
        for (int i = 0; i < markerNames.Length; ++i)
        {
            markers[i].name = markerNames[i];
            markers[i].recorder = ProfilerRecorder.StartNew(ProfilerCategory.Scripts, markerNames[i], 64, options);
        }

        string path = Path.Combine(Directory.GetParent(Application.dataPath).FullName, "BenchmarkResults.txt");
        writer = new StreamWriter(path, false);
        writer.WriteLine("run,station,useGjk,ticks,runtime_ms,fixed_sum_ms,fixed_mean_ms,fixed_max_ms,collision_sum_ms,collision_mean_ms,collision_max_ms,max_abs_x,max_abs_dy,end_x,end_y,end_z,clip_sum,clip_max,clip_ticks,unstuck_sum,ground_flips");
        writer.WriteLine("profiler,station,useGjk,marker,calls,total_ms,mean_ms,max_frame_ms");
        writer.WriteLine("tick,station,useGjk,tick,x,y,z,dx,dy,dz,vx,vy,vz,clip,min_fraction,unstuck,grounded,ground_changed,fixed_ms,collision_ms");
        runClock = new Stopwatch();
        runIndex = 0;
        BeginRun();
    }

    void Update()
    {
        if (movement == null)
            return;
        if (suiteDone)
            return;
        movement.SetInputs(requestJump, false, false, false, false, 0f, Forward());
    }

    void FixedUpdate()
    {
        if (suiteDone)
            return;
        tick++;
        requestJump = station == Station.Wall && tick >= 331 && tick <= 334;
    }

    void LateUpdate()
    {
        if (suiteDone || movement == null)
            return;

        DrainProfilers();
        DrainTicks();

        if (tick < EndTick())
            return;

        FinishRun();
        runIndex++;
        if (runIndex >= stations.Length * 2)
        {
            suiteDone = true;
            CloseWriter();
            RestoreStart();
            return;
        }
        BeginRun();
    }

    void OnDestroy()
    {
        if (movement != null)
            movement.recordTicks = false;
        CloseWriter();
        DisposeProfilers();
    }

    void BeginRun()
    {
        station = stations[runIndex / 2];
        useGjk = runIndex % 2 == 0;
        tick = 0;
        requestJump = false;
        sampledTicks = 0;
        fixedSumMs = 0;
        fixedMaxMs = 0;
        collisionSumMs = 0;
        collisionMaxMs = 0;
        clipSum = 0;
        clipMax = 0;
        clipTicks = 0;
        unstuckSum = 0;
        groundFlips = 0;
        maxAbsX = 0;
        maxAbsDy = 0;
        details.Clear();
        for (int i = 0; i < markers.Length; ++i)
        {
            markers[i].totalNs = 0;
            markers[i].calls = 0;
            markers[i].maxFrameNs = 0;
        }

        movement.useGjk = useGjk;
        movement.recordTicks = true;
        movement.ResetSimulation();
        runStart = StartPosition();
        transform.SetPositionAndRotation(runStart, Quaternion.identity);
        runClock.Restart();
    }

    void FinishRun()
    {
        runClock.Stop();
        double ticks = sampledTicks > 0 ? sampledTicks : 1;
        Vector3 end = transform.position;
        writer.WriteLine(string.Format(
            CultureInfo.InvariantCulture,
            "run,{0},{1},{2},{3:F3},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4},{9:F4},{10:F4},{11:F4},{12:F4},{13:F4},{14:F4},{15:F4},{16:F4},{17},{18:F4},{19}",
            station,
            useGjk,
            sampledTicks,
            runClock.Elapsed.TotalMilliseconds,
            fixedSumMs,
            fixedSumMs / ticks,
            fixedMaxMs,
            collisionSumMs,
            collisionSumMs / ticks,
            collisionMaxMs,
            maxAbsX,
            maxAbsDy,
            end.x,
            end.y,
            end.z,
            clipSum,
            clipMax,
            clipTicks,
            unstuckSum,
            groundFlips));

        double nsToMs = 1.0 / 1e6;
        for (int i = 0; i < markers.Length; ++i)
        {
            double totalMs = markers[i].totalNs * nsToMs;
            double calls = markers[i].calls > 0 ? markers[i].calls : 0;
            double mean = calls > 0 ? totalMs / calls : 0;
            writer.WriteLine(string.Format(
                CultureInfo.InvariantCulture,
                "profiler,{0},{1},{2},{3},{4:F4},{5:F4},{6:F4}",
                station,
                useGjk,
                markers[i].name,
                markers[i].calls,
                totalMs,
                mean,
                markers[i].maxFrameNs * nsToMs));
        }

        for (int i = 0; i < details.Count; ++i)
            writer.WriteLine(details[i]);
        writer.Flush();
    }

    void DrainTicks()
    {
        var samples = movement.recordedTicks;
        int first = tick - samples.Count + 1;
        for (int i = 0; i < samples.Count; ++i)
        {
            MovementTick sample = samples[i];
            int sampleTick = first + i;
            sampledTicks++;
            fixedSumMs += sample.fixedMs;
            collisionSumMs += sample.collisionMs;
            if (sample.fixedMs > fixedMaxMs)
                fixedMaxMs = sample.fixedMs;
            if (sample.collisionMs > collisionMaxMs)
                collisionMaxMs = sample.collisionMs;
            clipSum += sample.clip;
            if (sample.clip > clipMax)
                clipMax = sample.clip;
            if (sample.clip > ClipEpsilon)
                clipTicks++;
            unstuckSum += sample.unstuck;
            if (sample.groundChanged)
                groundFlips++;

            float absX = Mathf.Abs(sample.position.x - runStart.x);
            float absDy = Mathf.Abs(sample.position.y - runStart.y);
            if (absX > maxAbsX)
                maxAbsX = absX;
            if (absDy > maxAbsDy)
                maxAbsDy = absDy;

            bool lateral = Mathf.Abs(sample.delta.x) > DriftEpsilon;
            bool vertical = Mathf.Abs(sample.delta.y) > DriftEpsilon && station != Station.Slope;
            bool clipped = sample.clip > ClipEpsilon;
            bool separated = sample.unstuck > DriftEpsilon;
            if (station == Station.Slope)
                vertical = Mathf.Abs(sample.delta.y) > 0.05f;
            if (!lateral && !vertical && !clipped && !separated && !sample.groundChanged)
                continue;

            details.Add(string.Format(
                CultureInfo.InvariantCulture,
                "tick,{0},{1},{2},{3:F4},{4:F4},{5:F4},{6:F4},{7:F4},{8:F4},{9:F4},{10:F4},{11:F4},{12:F4},{13:F4},{14:F4},{15},{16},{17:F4},{18:F4}",
                station,
                useGjk,
                sampleTick,
                sample.position.x,
                sample.position.y,
                sample.position.z,
                sample.delta.x,
                sample.delta.y,
                sample.delta.z,
                sample.velocity.x,
                sample.velocity.y,
                sample.velocity.z,
                sample.clip,
                sample.minFraction,
                sample.unstuck,
                sample.grounded ? 1 : 0,
                sample.groundChanged ? 1 : 0,
                sample.fixedMs,
                sample.collisionMs));
        }
        samples.Clear();
    }

    void DrainProfilers()
    {
        for (int i = 0; i < markers.Length; ++i)
        {
            if (!markers[i].recorder.Valid)
                continue;
            profilerSamples.Clear();
            markers[i].recorder.CopyTo(profilerSamples, true);
            for (int s = 0; s < profilerSamples.Count; ++s)
            {
                ProfilerRecorderSample sample = profilerSamples[s];
                markers[i].totalNs += sample.Value;
                markers[i].calls += sample.Count > 0 ? sample.Count : 1;
                if (sample.Value > markers[i].maxFrameNs)
                    markers[i].maxFrameNs = sample.Value;
            }
        }
    }

    void RestoreStart()
    {
        movement.recordTicks = false;
        movement.useGjk = savedUseGjk;
        movement.ResetSimulation();
        movement.SetInputs(false, false, false, false, false, 0f, 0f);
        transform.SetPositionAndRotation(savedPosition, savedRotation);
        if (cameraController != null)
        {
            cameraController.xRotation = savedPitch;
            cameraController.yRotation = savedYaw;
            cameraController.enabled = savedCameraEnabled;
            cameraController.transform.SetPositionAndRotation(savedCameraPosition, savedCameraRotation);
        }
        if (input != null)
            input.enabled = savedInputEnabled;
    }

    float Forward()
    {
        if (station == Station.Wall || station == Station.Slope)
            return tick > 66 ? 1f : 0f;
        return 0f;
    }

    int EndTick()
    {
        switch (station)
        {
            case Station.Stand: return 726;
            case Station.Wall: return 400;
            case Station.Slope: return 330;
            default: return 30;
        }
    }

    Vector3 StartPosition()
    {
        switch (station)
        {
            case Station.Stand: return new Vector3(0f, 41.7f, 0f);
            case Station.Wall: return new Vector3(0f, 41.7f, 200f);
            case Station.Slope: return new Vector3(0f, 41.7f, 800f);
            default: return new Vector3(0f, 110f, 1600f);
        }
    }

    void CloseWriter()
    {
        if (writer == null)
            return;
        writer.Flush();
        writer.Dispose();
        writer = null;
    }

    void DisposeProfilers()
    {
        if (markers == null)
            return;
        for (int i = 0; i < markers.Length; ++i)
        {
            if (markers[i].recorder.Valid)
                markers[i].recorder.Dispose();
        }
        markers = null;
    }
}
