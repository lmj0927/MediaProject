using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.SceneManagement;
using Fusion;
using Fusion.Addons.Physics;
using Fusion.Sockets;
using UnityEngine.UIElements;

/// <summary>
/// Fusion Host/Client 세션 시작, 플레이어 스폰, 로컬 입력 수집.
/// </summary>
public class BasicSpawner : MonoBehaviour, INetworkRunnerCallbacks
{
    [SerializeField] private NetworkPrefabRef _playerPrefab;
    [SerializeField] private InputActionAsset _inputActions;
    [SerializeField] private Transform _spawnPoint;
    [Header("Transport recovery")]
    [SerializeField] private PlatformTilt _transport;
    [SerializeField] private Transform _waterSurface;
    [SerializeField] private Transform[] _checkpoints;

    private NetworkRunner _runner;
    private RoomSession _roomSession;
    private ObstacleMotionRegistry _obstacleMotions;
    private TransportRecovery _transportRecovery;
    private PlayerInputReader _playerInput;
    private CourseArrivalSequence arrival;

    /// <summary>접속 중인 플레이어별 스폰된 아바타.</summary>
    private readonly Dictionary<PlayerRef, NetworkObject> _spawnedCharacters = new Dictionary<PlayerRef, NetworkObject>();

    private void Awake()
    {
        if (_transport != null) arrival = _transport.GetComponent<CourseArrivalSequence>();
        if (_transport != null && _waterSurface != null && _spawnPoint != null)
            _transportRecovery = new TransportRecovery(_transport, _waterSurface, _spawnPoint, _checkpoints, _spawnedCharacters);
    }

    private void OnEnable()
    {
        BindInputActions();
    }

    private void OnDisable() => _playerInput?.Disable();

    private void OnDestroy()
    {
        if (_runner != null && _roomSession != null)
            _runner.RemoveCallbacks(this);
    }

    internal bool TryGetAvatar(PlayerRef player, out NetworkObject avatar) =>
        _spawnedCharacters.TryGetValue(player, out avatar);

    internal void EnterPortal(PlayerRef player)
    {
        if (_spawnedCharacters.Remove(player, out var avatar))
        {
            avatar.GetComponent<Player>().ReleaseHoldRelationships();
            _runner.Despawn(avatar);
        }
    }

    /// <summary>Player 액션 맵에서 Move/Jump/Hold/Throw/Stamp를 찾아 활성화한다.</summary>
    private void BindInputActions()
    {
        if (_inputActions == null)
        {
            Debug.LogError("BasicSpawner: InputActionAsset is not assigned.");
            return;
        }

        var playerMap = _inputActions.FindActionMap("Player");
        if (playerMap == null)
        {
            Debug.LogError("BasicSpawner: 'Player' action map not found.");
            return;
        }

        _playerInput = new PlayerInputReader(playerMap);
        _playerInput.Enable();
    }

    public void OnConnectedToServer(NetworkRunner runner) { }
    public void OnConnectFailed(NetworkRunner runner, NetAddress remoteAddress, NetConnectFailedReason reason) { }
    public void OnConnectRequest(NetworkRunner runner, NetworkRunnerCallbackArgs.ConnectRequest request, byte[] token) { }
    public void OnCustomAuthenticationResponse(NetworkRunner runner, Dictionary<string, object> data) { }
    public void OnDisconnectedFromServer(NetworkRunner runner, NetDisconnectReason reason) { }
    public void OnHostMigration(NetworkRunner runner, HostMigrationToken hostMigrationToken) { }

    /// <summary>
    /// 매 틱 로컬 입력을 NetworkInputData로 채워 Runner에 전달한다.
    /// 시뮬/권한 처리는 Player.FixedUpdateNetwork에서 한다.
    /// </summary>
    public void OnInput(NetworkRunner runner, NetworkInput input) =>
        input.Set(_playerInput?.Read() ?? default);

    public void OnInputMissing(NetworkRunner runner, PlayerRef player, NetworkInput input) { }
    public void OnObjectEnterAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }
    public void OnObjectExitAOI(NetworkRunner runner, NetworkObject obj, PlayerRef player) { }

    /// <summary>Host만 플레이어 프리팹을 Spawn하고 Input Authority를 부여한다.</summary>
    public void OnPlayerJoined(NetworkRunner runner, PlayerRef player)
    {
        if (!runner.IsServer || _spawnedCharacters.ContainsKey(player))
            return;

        NetworkObject prefab = null;
        Vector3 position = _transportRecovery?.GetSpawnPosition() ?? _spawnPoint.position;
        if (_roomSession != null)
        {
            if (!_roomSession.TryGetSelection(player, out var selection)) return;
            prefab = selection.Prefab;
            if (_transportRecovery != null)
            {
                int playerCount = 0;
                foreach (var _ in runner.ActivePlayers) playerCount++;
                position = _transportRecovery.GetGroupSpawnPosition(_spawnedCharacters.Count, playerCount);
            }
            else
            {
                Vector3 offset = new Vector3(selection.Character % 3 - 1, 0f, selection.Character / 3 - 0.5f) * 1.15f;
                position = _spawnPoint.position + _spawnPoint.rotation * offset;
            }
        }
        int slot = arrival != null && arrival.IsPresenting ? arrival.FreeSlot() : -1;
        if (slot >= 0) position = arrival.PositionAt(slot, arrival.Elapsed, out _);
        var rotation = slot >= 0 ? Quaternion.LookRotation(arrival.Forward) : Quaternion.identity;
        var avatar = prefab != null ? runner.Spawn(prefab, position, rotation, player)
                                    : runner.Spawn(_playerPrefab, position, rotation, player);
        _spawnedCharacters.Add(player, avatar);
        if (slot >= 0) arrival.Board(avatar.GetComponent<Player>(), slot);
    }

    /// <summary>퇴장한 플레이어 아바타를 Despawn한다.</summary>
    public void OnPlayerLeft(NetworkRunner runner, PlayerRef player)
    {
        if (runner.IsServer && _spawnedCharacters.TryGetValue(player, out NetworkObject networkObject))
        {
            runner.Despawn(networkObject);
            _spawnedCharacters.Remove(player);
        }
    }

    public void OnReliableDataProgress(NetworkRunner runner, PlayerRef player, ReliableKey key, float progress) { }
    public void OnReliableDataReceived(NetworkRunner runner, PlayerRef player, ReliableKey key, ReadOnlySpan<byte> data) { }
    public void OnSceneLoadDone(NetworkRunner runner)
    {
        _obstacleMotions?.CaptureLoadedScenes();
    }
    public void OnSceneLoadStart(NetworkRunner runner) { }
    public void OnSessionListUpdated(NetworkRunner runner, List<SessionInfo> sessionList) { }
    public void OnShutdown(NetworkRunner runner, ShutdownReason shutdownReason)
    {
        _obstacleMotions?.Restore();
    }

    public void AttachRoomRunner(NetworkRunner runner, RoomSession room)
    {
        if (_runner != null)
            return;

        _roomSession = room;
        _runner = runner;
        _obstacleMotions = new ObstacleMotionRegistry();
        _obstacleMotions.CaptureLoadedScenes();
        runner.AddCallbacks(this);
        runner.ProvideInput = true;

        if (runner.IsServer)
        {
            AddHostPhysicsStepper();
            foreach (var player in runner.ActivePlayers)
                OnPlayerJoined(runner, player);
        }
    }

    private void AddHostPhysicsStepper()
    {
        if (GetComponent<HostPhysicsStepper>() != null)
            return;

        var stepper = gameObject.AddComponent<HostPhysicsStepper>();
        stepper.SetObstacleMotions(_obstacleMotions);
        stepper.SetTransportRecovery(_transportRecovery);
        _runner.AddGlobal(stepper);
    }

    /// <summary>NetworkRunner를 붙이고 Host 또는 Client로 세션을 시작한다.</summary>
    async void StartGame(GameMode mode)
    {
        _obstacleMotions = new ObstacleMotionRegistry();
        _obstacleMotions.CaptureLoadedScenes();
        _runner = gameObject.AddComponent<NetworkRunner>();
        _runner.ProvideInput = true;

        var scene = SceneManager.GetActiveScene();
        var args = new StartGameArgs { GameMode = mode, SessionName = "TestRoom" };
#if UNITY_EDITOR
        if (scene.buildIndex < 0 && TryGetComponent<TraversalSceneManager>(out var previewManager))
        {
            previewManager.ScenePath = scene.path;
            args.Scene = previewManager.GetSceneRef(scene.path);
            args.SceneManager = previewManager;
            args.SessionName += "-" + scene.name;
            args.IsVisible = false;
        }
        else
#endif
        {
            args.Scene = SceneRef.FromIndex(scene.buildIndex);
            args.SceneManager = gameObject.AddComponent<NetworkSceneManagerDefault>();
        }

        var result = await _runner.StartGame(args);

        if (result.Ok && _runner.IsServer)
            AddHostPhysicsStepper();
        else if (!result.Ok)
        {
            _obstacleMotions.Restore();
        }
    }

    private void OnGUI()
    {
        if (_runner == null && RoomSession.Active == null)
        {
            if (GUI.Button(new Rect(0, 0, 200, 40), "Host"))
                StartGame(GameMode.Host);

            if (GUI.Button(new Rect(0, 40, 200, 40), "Join"))
                StartGame(GameMode.Client);
        }
    }
}
