using Microsoft.AspNetCore.SignalR;

namespace CoffeeAgent.Hubs
{
    public class CafeHub : Hub
    {
        // Thông báo có đơn mới từ bàn khách gửi tới Pha chế & Thu ngân
        public async Task GuiDonMoi(string tenBan, string noiDung)
        {
            await Clients.All.SendAsync("NhanDonMoi", tenBan, noiDung);
        }

        // Thông báo Pha chế đã cập nhật trạng thái món cho Thu ngân & Khách biết
        public async Task CapNhatTrangThaiMon(string tenBan, string trangThai)
        {
            await Clients.All.SendAsync("CapNhatPhaChe", tenBan, trangThai);
        }

        // Thông báo khách gọi hỗ trợ / yêu cầu thanh toán tới Thu ngân
        public async Task GuiYeuCauHoTro(string tenBan, string loaiYeuCau, string noiDung)
        {
            await Clients.All.SendAsync("NhanYeuCauHoTro", tenBan, loaiYeuCau, noiDung);
        }
    }
}