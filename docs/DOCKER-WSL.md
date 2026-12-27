# Chạy Docker trên Windows không cần Docker Desktop (WSL2 + Docker Engine)

Docker Desktop nặng vì kèm GUI, nhiều process nền và VM riêng. Tài liệu này thay nó bằng
**Docker Engine chạy thẳng trong WSL2 (Ubuntu)**, điều khiển hoàn toàn bằng CLI — gõ được
ngay trong PowerShell.

---

## 1. WSL là gì và tại sao Docker chạy được

**Docker không chạy native trên Windows** — đúng. Container thực chất là tính năng của
**nhân Linux** (namespaces, cgroups). Image `postgres`, `redis`, `kafka`, các service .NET
của dự án đều là *Linux container*, nên bắt buộc phải có một nhân Linux đang chạy ở đâu đó.

**WSL2 (Windows Subsystem for Linux 2)** là tính năng có sẵn của Windows: chạy một **nhân
Linux thật** (do Microsoft build) trong một VM Hyper-V siêu nhẹ, khởi động ~1–2 giây, RAM
cấp phát động. Trên đó cài được Ubuntu như một máy Linux bình thường.

```
┌─────────────────────────── Windows 10 ───────────────────────────┐
│  PowerShell ── docker ps ──► wsl.exe ──┐                         │
│  Rider / dotnet run ── localhost:5432 ─┼──┐  (port tự forward)   │
│  Trình duyệt ── localhost:5173 ────────┘  │                      │
│                                           ▼                      │
│  ┌──────────── VM WSL2 (nhân Linux) ──────────────────────────┐  │
│  │  Ubuntu-24.04                                               │  │
│  │    dockerd (systemd) ──► postgres │ redis │ kafka │ ...     │  │
│  │    /mnt/c, /mnt/d  = ổ đĩa Windows được mount vào           │  │
│  └─────────────────────────────────────────────────────────────┘  │
└──────────────────────────────────────────────────────────────────┘
```

**Docker Desktop thực ra cũng làm y hệt** — nó chạy một distro WSL2 ẩn tên `docker-desktop`
rồi bọc GUI + extension + Kubernetes + auto-update bên ngoài. Ta bỏ lớp bọc đó, chỉ giữ phần lõi.

> `dockerd.exe` "native Windows" có tồn tại nhưng **chỉ chạy Windows container** — không dùng
> được cho image Linux như redis/postgres.

| | Docker Desktop | WSL2 + Docker Engine |
|---|---|---|
| GUI | Có | Không (CLI, tuỳ chọn `lazydocker`) |
| RAM nền khi idle | ~1.5–3 GB | vài trăm MB |
| Giới hạn tài nguyên | qua GUI | `~/.wslconfig` |
| License doanh nghiệp | Cần trả phí (>250 người) | Miễn phí |

---

## 2. Cài đặt

### 2.1. Yêu cầu
- Windows 10 build 19041+ hoặc Windows 11, bật ảo hoá trong BIOS.
- Đã **gỡ Docker Desktop** (tránh lẫn `docker.exe` / docker context).
  Volume cũ của Docker Desktop không tự chuyển sang — cần thì dump DB trước khi gỡ.

### 2.2. Cài Ubuntu trên WSL2 (PowerShell **Admin**)
```powershell
wsl --update
wsl --set-default-version 2
wsl --install -d Ubuntu-24.04      # tạo username/password Linux khi được hỏi
```

### 2.3. Giới hạn tài nguyên — `C:\Users\<bạn>\.wslconfig`
```ini
[wsl2]
memory=12GB
processors=6
swap=8GB

[experimental]
# trả RAM lại cho Windows khi rảnh
autoMemoryReclaim=gradual
```
> Comment phải nằm **dòng riêng**, không viết sau giá trị. Sửa xong chạy `wsl --shutdown`.

### 2.4. Cài Docker Engine trong Ubuntu
Mở Ubuntu (`wsl`), rồi:
```bash
cd ~
sudo apt-get update
sudo apt-get install -y ca-certificates curl
sudo install -m 0755 -d /etc/apt/keyrings
sudo curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
sudo chmod a+r /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" \
  | sudo tee /etc/apt/sources.list.d/docker.list
sudo apt-get update
sudo apt-get install -y docker-ce docker-ce-cli containerd.io docker-buildx-plugin docker-compose-plugin

sudo usermod -aG docker $USER                                   # dùng docker không cần sudo
printf '[boot]\nsystemd=true\n' | sudo tee /etc/wsl.conf        # dockerd tự chạy cùng WSL
```
Thoát Ubuntu, trong PowerShell: `wsl --shutdown`. Kiểm tra:
```powershell
wsl docker run --rm hello-world     # thấy "Hello from Docker!" là xong
```

> **Không paste được vào terminal?** Cửa sổ PowerShell/console cổ điển: **chuột phải** = paste.
> Nên dùng **Windows Terminal** (Microsoft Store) — Ctrl+V / Ctrl+Shift+V.

---

## 3. Gọi `docker` từ PowerShell

File `Documents\PowerShell\docker-wsl.ps1`, được nạp từ profile của cả PowerShell 7
(`Documents\PowerShell\Microsoft.PowerShell_profile.ps1`) lẫn Windows PowerShell 5.1
(`Documents\WindowsPowerShell\Microsoft.PowerShell_profile.ps1`) bằng dòng:

```powershell
. "$env:USERPROFILE\Documents\PowerShell\docker-wsl.ps1"
```

Nội dung `docker-wsl.ps1`:

```powershell
$global:DockerWslDistro = 'Ubuntu-24.04'

# WSL tự tắt distro khi không còn tiến trình wsl.exe nào (~vài chục giây), kéo theo
# mọi container. Giữ một `sleep` ẩn chạy nền để distro sống tới khi gọi docker-off.
function Start-DockerKeepAlive {
    if ($global:DockerKeepAlive -and -not $global:DockerKeepAlive.HasExited) { return }
    $running = Get-CimInstance Win32_Process -Filter "Name = 'wsl.exe'" |
        Where-Object { $_.CommandLine -like '*--exec sleep infinity*' }
    if ($running) { return }
    $global:DockerKeepAlive = Start-Process wsl.exe -WindowStyle Hidden -PassThru -ArgumentList `
        "-d $global:DockerWslDistro --exec sleep infinity"
}

# Chuyển thư mục hiện tại (D:\...) thành thư mục làm việc trong WSL (/mnt/d/...),
# nhờ vậy `docker compose` tìm được docker-compose.yml như khi đứng trong Linux.
function docker {
    Start-DockerKeepAlive
    $loc = Get-Location
    $cwd = if ($loc.Provider.Name -eq 'FileSystem') { $loc.ProviderPath } else { $HOME }
    wsl.exe -d $global:DockerWslDistro --cd $cwd --exec docker @args
}

function dps    { docker ps -a --format 'table {{.Names}}\t{{.Status}}\t{{.Ports}}' @args }
function dstats { docker stats @args }
function dc     { docker compose @args }
function dcu    { docker compose up -d @args }
function dcd    { docker compose down @args }
function dcps   { docker compose ps @args }
function dcl    { docker compose logs -f --tail 100 @args }
function dsh    { param([Parameter(Mandatory)][string]$Container, [string]$Shell = 'sh')
                  docker exec -it $Container $Shell }
function infra-up   { docker compose up -d postgres redis kafka @args }
function infra-down { docker compose stop postgres redis kafka @args }
function wsl-freemem {
    wsl.exe -d $global:DockerWslDistro -u root -- sh -c 'sync; echo 1 > /proc/sys/vm/drop_caches; free -h'
}
function docker-off { wsl.exe --shutdown }
```

### Bảng lệnh

| Lệnh | Tương đương | Ghi chú |
|---|---|---|
| `docker ...` | `docker ...` | Mọi lệnh docker như bình thường |
| `dps` | `docker ps -a` (gọn) | Tên / trạng thái / port |
| `dstats` | `docker stats` | CPU/RAM từng container (thay tab Stats của Desktop) |
| `dc ...` | `docker compose ...` | |
| `dcu [svc...]` | `docker compose up -d` | `dcu` = toàn bộ, `dcu postgres redis` = chọn lọc |
| `dcd [-v]` | `docker compose down` | `-v` xoá luôn volume (mất dữ liệu) |
| `dcps` | `docker compose ps` | |
| `dcl [svc]` | `docker compose logs -f --tail 100` | Ctrl+C để thoát |
| `dsh <container> [shell]` | `docker exec -it ... sh` | `dsh ecom-postgres bash` |
| `infra-up` / `infra-down` | | Chỉ postgres + redis + kafka |
| `wsl-freemem` | `echo 1 > /proc/sys/vm/drop_caches` | Xả cache file của Linux → Vmmem giảm, container vẫn chạy |
| `docker-off` | `wsl --shutdown` | Dừng mọi container, trả RAM cho Windows |

Các lệnh `dc*` / `infra-*` phải chạy **trong thư mục repo** (hoặc thư mục con).

---

## 4. Sử dụng hằng ngày với dự án

```powershell
cd D:\CV\repositories\ecommerce-microservices

# Cách A — chỉ hạ tầng trong Docker, service chạy bằng Rider / dotnet run
infra-up
dcps

# Cách B — chạy toàn bộ hệ thống trong Docker
dcu --build

# Vào trong container
docker exec -it ecom-redis redis-cli
docker exec -it ecom-postgres psql -U postgres
docker exec -it ecom-kafka kafka-topics --bootstrap-server kafka:29092 --list

# Xong việc
infra-down        # hoặc: dcd
docker-off        # tắt hẳn WSL nếu cần RAM
```

Port container map ra được truy cập từ Windows qua `localhost` như cũ
(`localhost:5432`, `:6379`, `:9092`, `:5000`, `:5173`, Kafka UI `:8090`...) —
không cần sửa `appsettings` hay connection string.

---

## 5. Coi WSL như một Docker server từ xa (VS Code / docker.exe chạy local)

Mô hình giống Rider: **IDE chạy local trên Windows**, chỉ việc điều khiển Docker là đi vào
WSL — y như quản lý một VPS. Kết nối qua **SSH** (có xác thực bằng key), không mở cổng
Docker API không mật khẩu.

```
VS Code / docker.exe (Windows) ──ssh://wsl-docker (localhost:2222, key)──► sshd (WSL) ──► dockerd
```

### 5.1. Phía WSL — SSH server chỉ nhận key
```bash
sudo apt-get install -y openssh-server
sudo tee /etc/ssh/sshd_config.d/10-wsl-docker.conf >/dev/null <<'EOF'
Port 2222
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin no
PubkeyAuthentication yes
AllowUsers <user-linux>
EOF
# Ubuntu 24.04 dùng ssh.socket: daemon-reload để generator nhận Port mới
sudo systemctl daemon-reload && sudo systemctl restart ssh.socket
```

### 5.2. Phía Windows — key, SSH config, Docker CLI, context
```powershell
ssh-keygen -t ed25519 -f $HOME\.ssh\id_ed25519_wsl -N '' -C windows-to-wsl-docker
# Chép nội dung id_ed25519_wsl.pub vào ~/.ssh/authorized_keys của user trong Ubuntu
```
Thêm vào `%USERPROFILE%\.ssh\config`:
```
Host wsl-docker
    HostName localhost
    Port 2222
    User <user-linux>
    IdentityFile ~/.ssh/id_ed25519_wsl
    IdentitiesOnly yes
    StrictHostKeyChecking accept-new
```
```powershell
winget install Docker.DockerCLI      # chỉ CLI, không phải Docker Desktop
winget install Docker.DockerCompose
# để `docker compose` (plugin) chạy được: chép docker-compose.exe vào %USERPROFILE%\.docker\cli-plugins\
docker context create wsl --docker "host=ssh://wsl-docker"
docker context use wsl
docker.exe ps                        # thấy container trong WSL là xong
```

### 5.3. VS Code (cửa sổ local bình thường, không phải Remote-WSL)
- Extension **Container Tools** (`ms-azuretools.vscode-containers`) phía Windows.
- `settings.json`: `"containers.containerClient": "com.microsoft.visualstudio.containers.docker"`
  (giá trị `...wslc` là runtime WSL Containers — **không chạy trên Windows 10**, báo
  *"The WSLC container runtime is not supported on this platform"*).
- Mở lại VS Code (để nhận PATH mới có `docker.exe`). Tab Containers dùng context hiện tại
  (`wsl`) → thấy và điều khiển được container, log, shell.

### 5.4. Giới hạn cần biết
| Việc | Ghi chú |
|---|---|
| Xem/stop/restart/log/shell container từ VS Code hoặc `docker.exe` | ✅ |
| `docker compose up` / *Compose Up* chạy từ **Windows** | ⚠️ Compose đọc file phía Windows; build vẫn chạy (context được gửi qua SSH), nhưng **bind mount đường dẫn tương đối** (`./deploy/postgres/...` của service postgres) thành `D:\...` — daemon Linux không mount được. Chạy compose bằng hàm `dcu` của PowerShell (thực thi trong WSL) thay vì từ VS Code. |
| WSL đang tắt | SSH không tự khởi động được WSL → VS Code báo không kết nối. Chạy `dps` (hoặc mở Rider) để bật WSL + keepalive. |
| Trong PowerShell, `docker` | Vẫn là **hàm** trong profile (chạy trong WSL, compose đúng đường dẫn). Muốn dùng CLI Windows thì gõ `docker.exe`. |

Remote-WSL của VS Code (`code --remote wsl+Ubuntu-24.04 ...`) vẫn dùng được nếu muốn
*mở code bên trong Linux* — đó là mô hình khác: extension và file chạy trong WSL.

---
## 6. Lưu ý & xử lý sự cố

| Hiện tượng | Nguyên nhân / cách xử lý |
|---|---|
| Mở PowerShell báo `profile.ps1 ... is not digitally signed` / `running scripts is disabled`, gõ `docker` không nhận | Execution policy của Windows PowerShell 5.1 đang là `AllSigned`/`Restricted`. Chạy (không cần Admin): `Set-ExecutionPolicy -Scope CurrentUser RemoteSigned`, rồi mở cửa sổ mới. |
| Rider: Settings → Docker → **WSL** báo `Cannot connect` | Cài `socat` trong Ubuntu: `sudo apt-get install -y socat`, khởi động lại Rider. |
| Rider báo `client version 1.24 is too old. Minimum supported API version is 1.40` | Rider bản cũ (2024.1) dùng API 1.24, Docker Engine 29 từ chối. Cách tốt nhất: cập nhật Rider. Tạm thời hạ mức API tối thiểu của daemon:<br>`sudo mkdir -p /etc/systemd/system/docker.service.d`<br>`printf '[Service]\nEnvironment=DOCKER_MIN_API_VERSION=1.24\n' \| sudo tee /etc/systemd/system/docker.service.d/min-api.conf`<br>`sudo systemctl daemon-reload && sudo systemctl restart docker` |
| Task Manager: `Vmmem` chiếm gần hết mức `memory=` trong `.wslconfig` | Thường là **page cache** (Linux giữ file vừa đọc khi pull/build image), không phải container dùng thật — xem bằng `wsl free -h` (cột `buff/cache`). Xả ngay: `wsl-freemem`. Về lâu dài: `autoMemoryReclaim=gradual` (cần `wsl --shutdown` để áp dụng) và/hoặc giảm `memory=`. |
| DBeaver/Rider báo `password authentication failed` với `localhost:5432`, hoặc một cổng container không vào được từ Windows | Cổng đó đang bị chương trình khác trên Windows chiếm (vd. PostgreSQL cài native — service `postgresql-x64-*`), nên `localhost` trỏ vào chương trình kia. Kiểm tra: `netstat -ano \| findstr :5432`. Dừng chương trình đó (`Stop-Service postgresql-x64-18; Set-Service postgresql-x64-18 -StartupType Manual`, cần Admin), rồi `docker-off` + `dcu` để WSL forward lại cổng. |
| Container tự tắt sau khi đóng terminal | WSL tắt distro khi idle. Hàm `docker` đã tự bật keepalive; nếu gọi qua `wsl docker ...` trực tiếp thì không có. Chạy một lệnh `dps` bất kỳ để bật lại. |
| `permission denied ... docker.sock` | Chưa vào nhóm docker: `sudo usermod -aG docker $USER` rồi `wsl --shutdown`. |
| `Cannot connect to the Docker daemon` | `wsl -u root systemctl status docker`; kiểm tra `/etc/wsl.conf` có `systemd=true`. |
| `docker compose up --build` chậm | Đọc file qua `/mnt/d` chậm hơn ext4 của Linux. Muốn nhanh: clone repo vào `~/src/` trong Ubuntu, mở bằng Rider/VS Code chế độ WSL. |
| Đường dẫn Windows trong tham số (`-f D:\...`, `-v D:\...:/x`) | Linux không hiểu — dùng đường dẫn tương đối hoặc `/mnt/d/...`. Thư mục hiện tại thì đã được chuyển tự động. |
| Ổ C đầy dần | Image/volume nằm trong `ext4.vhdx` của distro. Dọn: `docker system prune -a` (thêm `--volumes` nếu chấp nhận mất dữ liệu). |
| Muốn có giao diện xem container | `lazydocker` (TUI trong terminal, rất nhẹ) — cài trong Ubuntu. |
| Cập nhật Docker | Trong Ubuntu: `sudo apt-get update && sudo apt-get upgrade`. |
| Gỡ toàn bộ | `wsl --unregister Ubuntu-24.04` (xoá distro + mọi image/volume), xoá dòng dot-source trong profile. |
