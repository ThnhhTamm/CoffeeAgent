using Microsoft.EntityFrameworkCore;
using CoffeeAgent.Models;

namespace CoffeeAgent.Data
{
    public class AppDbContext : DbContext
    {
        public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

        public DbSet<Ban> Bans { get; set; }
        public DbSet<DanhMuc> DanhMucs { get; set; }
        public DbSet<SanPham> SanPhams { get; set; }
        public DbSet<HoaDon> HoaDons { get; set; }
        public DbSet<ChiTietHoaDon> ChiTietHoaDons { get; set; }
        public DbSet<YeuCauHoTro> YeuCauHoTros { get; set; }
        public DbSet<TaiKhoan> TaiKhoans { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            // 1. 6 Danh mục thực tế
            modelBuilder.Entity<DanhMuc>().HasData(
                new DanhMuc { MaDanhMuc = 1, TenDanhMuc = "Cà phê truyền thống & Máy" },
                new DanhMuc { MaDanhMuc = 2, TenDanhMuc = "Trà trái cây nhiệt đới" },
                new DanhMuc { MaDanhMuc = 3, TenDanhMuc = "Trà sữa & Macchiato" },
                new DanhMuc { MaDanhMuc = 4, TenDanhMuc = "Đá xay (Ice Blended)" },
                new DanhMuc { MaDanhMuc = 5, TenDanhMuc = "Nước ép & Sinh tố" },
                new DanhMuc { MaDanhMuc = 6, TenDanhMuc = "Bánh ngọt & Ăn nhẹ" }
            );

            // 2. 50 Món thực tế của quán cà phê
            modelBuilder.Entity<SanPham>().HasData(
                // Danh mục 1: Cà phê (12 món)
                new SanPham { MaSanPham = 1, TenSanPham = "Cà phê đen đá", DonGia = 25000, MoTa = "Cà phê Robusta rang mộc đậm vị, đắng thanh hậu ngọt", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 2, TenSanPham = "Cà phê đen nóng", DonGia = 25000, MoTa = "Cà phê phin truyền thống giữ ấm, thơm nồng", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 3, TenSanPham = "Cà phê nâu đá", DonGia = 29000, MoTa = "Cà phê phin đậm đà hòa quyện sữa đặc béo ngậy", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 4, TenSanPham = "Cà phê nâu nóng", DonGia = 29000, MoTa = "Sữa đặc ấm nóng quyện cùng cốt cà phê nguyên chất", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 5, TenSanPham = "Bạc xỉu đá", DonGia = 32000, MoTa = "Nhiều sữa tươi và sữa đặc, vị cà phê nhẹ nhàng dễ uống", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 6, TenSanPham = "Cà phê muối Huế", DonGia = 35000, MoTa = "Lớp kem muối mặn béo mịn phủ trên nền cà phê đậm vị", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 7, TenSanPham = "Cà phê cốt dừa", DonGia = 39000, MoTa = "Cốt dừa xay tuyết béo thơm kết hợp cà phê phin", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 8, TenSanPham = "Cà phê trứng Hà Nội", DonGia = 42000, MoTa = "Kem trứng đánh bông mịn như tiramisu phủ trên cà phê nóng", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 9, TenSanPham = "Americano đá", DonGia = 35000, MoTa = "Espresso Arabica pha loãng với nước tinh khiết, thanh mát", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 10, TenSanPham = "Latte nóng nghệ thuật", DonGia = 45000, MoTa = "Espresso kết hợp sữa tươi đánh nóng tạo hình mịn màng", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 11, TenSanPham = "Cappuccino đá", DonGia = 45000, MoTa = "Cân bằng giữa Espresso, sữa tươi và lớp bọt sữa dày", DangBan = true, MaDanhMuc = 1 },
                new SanPham { MaSanPham = 12, TenSanPham = "Caramel Macchiato", DonGia = 49000, MoTa = "Sữa tươi thơm vani, Espresso và sốt caramel ngọt ngào", DangBan = false, MaDanhMuc = 1 },

                // Danh mục 2: Trà trái cây (10 món)
                new SanPham { MaSanPham = 13, TenSanPham = "Trà đào cam sả", DonGia = 39000, MoTa = "Trà đen thanh mát kết hợp đào miếng giòn, cam vàng và sả tươi", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 14, TenSanPham = "Trà vải hoa hồng", DonGia = 39000, MoTa = "Hương hoa hồng dịu nhẹ cùng trái vải ngâm ngọt thanh", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 15, TenSanPham = "Trà sen vàng kem phô mai", DonGia = 45000, MoTa = "Trà ô long sen bùi bùi phủ lớp kem cheese mặn béo", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 16, TenSanPham = "Trà dâu tằm pha lê", DonGia = 39000, MoTa = "Mứt dâu tằm Đà Lạt chua ngọt giải nhiệt cực đã", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 17, TenSanPham = "Trà chanh giã tay Quảng Đông", DonGia = 32000, MoTa = "Chanh vàng thơm tinh dầu vỏ giã tay cùng trà nhài", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 18, TenSanPham = "Trà ổi hồng hạt chia", DonGia = 38000, MoTa = "Vị ổi hồng thơm lừng kết hợp hạt chia tốt cho sức khỏe", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 19, TenSanPham = "Trà mãng cầu tươi", DonGia = 42000, MoTa = "Mãng cầu xiêm dầm tươi chua ngọt tự nhiên trên nền trà nhài", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 20, TenSanPham = "Trà nhiệt đới chanh leo", DonGia = 39000, MoTa = "Mix xoài, dứa, chanh leo tươi mát giàu vitamin C", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 21, TenSanPham = "Trà dưa lưới thanh mát", DonGia = 39000, MoTa = "Hương dưa lưới Nhật Bản ngọt dịu, ít calo", DangBan = true, MaDanhMuc = 2 },
                new SanPham { MaSanPham = 22, TenSanPham = "Trà quất mật ong nha đam", DonGia = 32000, MoTa = "Mật ong rừng ấm dịu cùng quất tươi và nha đam giòn", DangBan = true, MaDanhMuc = 2 },

                // Danh mục 3: Trà sữa & Macchiato (9 món)
                new SanPham { MaSanPham = 23, TenSanPham = "Trà sữa truyền thống trân châu", DonGia = 35000, MoTa = "Hồng trà đậm vị sữa béo kèm trân châu đen dẻo mềm", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 24, TenSanPham = "Trà sữa Ô long nướng", DonGia = 39000, MoTa = "Trà ô long rang thơm mùi khói nhẹ, hậu vị thanh không ngấy", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 25, TenSanPham = "Sữa tươi trân châu đường đen", DonGia = 42000, MoTa = "Sữa tươi thanh trùng không đường quyện trân châu nấu đường đen", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 26, TenSanPham = "Matcha Latte Nhật Bản", DonGia = 45000, MoTa = "Bột trà xanh Uji nguyên chất đánh mịn cùng sữa tươi", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 27, TenSanPham = "Trà sữa Khoai môn nghiền", DonGia = 42000, MoTa = "Khoai môn tươi nghiền bùi béo hòa cùng trà sữa nhài", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 28, TenSanPham = "Hồng trà Kem Cheese", DonGia = 39000, MoTa = "Hồng trà nguyên lá thanh mát phủ lớp kem phô mai sánh mịn", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 29, TenSanPham = "Trà sữa Thái xanh", DonGia = 35000, MoTa = "Trà xanh Thái Lan thơm mùi thảo mộc đặc trưng", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 30, TenSanPham = "Trà sữa Socola Bỉ", DonGia = 42000, MoTa = "Vị cacao nguyên chất đắng nhẹ quyện sữa tươi", DangBan = true, MaDanhMuc = 3 },
                new SanPham { MaSanPham = 31, TenSanPham = "Trà sữa Bá Tước (Earl Grey)", DonGia = 39000, MoTa = "Hương cam Bergamot sang trọng đặc trưng của trà Anh Quốc", DangBan = false, MaDanhMuc = 3 },

                // Danh mục 4: Đá xay (6 món)
                new SanPham { MaSanPham = 32, TenSanPham = "Matcha đá xay kem tươi", DonGia = 49000, MoTa = "Trà xanh Nhật Bản xay nhuyễn cùng đá tuyết và kem whipping", DangBan = true, MaDanhMuc = 4 },
                new SanPham { MaSanPham = 33, TenSanPham = "Cookie Oreo đá xay", DonGia = 49000, MoTa = "Bánh quy Oreo giòn tan xay cùng sữa tươi và kem béo", DangBan = true, MaDanhMuc = 4 },
                new SanPham { MaSanPham = 34, TenSanPham = "Caramel Cà phê đá xay", DonGia = 49000, MoTa = "Cà phê Espresso xay lạnh cùng sốt caramel thơm lừng", DangBan = true, MaDanhMuc = 4 },
                new SanPham { MaSanPham = 35, TenSanPham = "Socola Chip đá xay", DonGia = 49000, MoTa = "Socola đậm đà kèm hạt choco chip giòn rụm", DangBan = true, MaDanhMuc = 4 },
                new SanPham { MaSanPham = 36, TenSanPham = "Việt quất sữa chua đá xay", DonGia = 45000, MoTa = "Sữa chua nguyên chất xay cùng mứt việt quất chua ngọt", DangBan = true, MaDanhMuc = 4 },
                new SanPham { MaSanPham = 37, TenSanPham = "Xoài nhiệt đới đá xay", DonGia = 45000, MoTa = "Xoài chín vàng xay mịn mát lạnh sảng khoái", DangBan = true, MaDanhMuc = 4 },

                // Danh mục 5: Nước ép & Sinh tố (7 món)
                new SanPham { MaSanPham = 38, TenSanPham = "Nước ép cam tươi nguyên chất", DonGia = 35000, MoTa = "100% cam sành vắt tươi không chất bảo quản", DangBan = true, MaDanhMuc = 5 },
                new SanPham { MaSanPham = 39, TenSanPham = "Nước ép dưa hấu bạc hà", DonGia = 32000, MoTa = "Dưa hấu đỏ ngọt mát thêm chút lá bạc hà tươi", DangBan = true, MaDanhMuc = 5 },
                new SanPham { MaSanPham = 40, TenSanPham = "Nước ép dứa táo xanh", DonGia = 38000, MoTa = "Hỗn hợp detox đẹp da, chua ngọt thanh khiết", DangBan = true, MaDanhMuc = 5 },
                new SanPham { MaSanPham = 41, TenSanPham = "Nước ép cà rốt cam vàng", DonGia = 38000, MoTa = "Giàu vitamin A và C, vị ngọt tự nhiên dễ uống", DangBan = true, MaDanhMuc = 5 },
                new SanPham { MaSanPham = 42, TenSanPham = "Sinh tố bơ sáp Đắk Lắk", DonGia = 45000, MoTa = "Bơ sáp dẻo mịn xay cùng sữa đặc và sữa tươi béo ngậy", DangBan = true, MaDanhMuc = 5 },
                new SanPham { MaSanPham = 43, TenSanPham = "Sinh tố dâu tây sữa chua", DonGia = 45000, MoTa = "Dâu tây tươi Đà Lạt xay cùng sữa chua dẻo", DangBan = true, MaDanhMuc = 5 },
                new SanPham { MaSanPham = 44, TenSanPham = "Sữa chua đánh đá cà phê", DonGia = 32000, MoTa = "Sữa chua dẻo đánh đá rưới thêm cốt cà phê đen thơm", DangBan = true, MaDanhMuc = 5 },

                // Danh mục 6: Bánh ngọt & Ăn nhẹ (6 món)
                new SanPham { MaSanPham = 45, TenSanPham = "Bánh Croissant bơ tỏi", DonGia = 35000, MoTa = "Bánh sừng bò ngàn lớp nướng giòn phủ sốt bơ tỏi thơm", DangBan = true, MaDanhMuc = 6 },
                new SanPham { MaSanPham = 46, TenSanPham = "Bánh Tiramisu Ý", DonGia = 42000, MoTa = "Phô mai Mascarpone mềm mịn thấm đẫm hương cà phê cacao", DangBan = true, MaDanhMuc = 6 },
                new SanPham { MaSanPham = 47, TenSanPham = "Bánh Mousse Chanh leo", DonGia = 39000, MoTa = "Cốt bánh mềm nhẹ phủ lớp thạch chanh leo chua thanh", DangBan = true, MaDanhMuc = 6 },
                new SanPham { MaSanPham = 48, TenSanPham = "Bánh Cheesecake nướng", DonGia = 45000, MoTa = "Bánh phô mai cháy Basque béo ngậy tan trong miệng", DangBan = true, MaDanhMuc = 6 },
                new SanPham { MaSanPham = 49, TenSanPham = "Bánh Bông lan trứng muối", DonGia = 35000, MoTa = "Cốt bánh mềm xốp phủ ruốc gà, sốt dầu trứng và trứng muối", DangBan = true, MaDanhMuc = 6 },
                new SanPham { MaSanPham = 50, TenSanPham = "Hướng dương rang mộc", DonGia = 15000, MoTa = "Hạt hướng dương rang giòn nhâm nhi trò chuyện", DangBan = true, MaDanhMuc = 6 }
            );

            // 3. 45 Bàn thực tế chia 3 khu vực (Tầng 1: 15 bàn, Tầng 2: 15 bàn, Sân vườn: 15 bàn)
            var danhSachBan = new List<Ban>();
            for (int i = 1; i <= 45; i++)
            {
                string khuVuc = i <= 15 ? "Tầng 1" : (i <= 30 ? "Tầng 2" : "Sân vườn");
                string soBan = i.ToString("D2");
                danhSachBan.Add(new Ban
                {
                    MaBan = i,
                    TenBan = $"{khuVuc} - Bàn {soBan}",
                    MaQR = $"BAN-{soBan}",
                    TrangThai = "Trong"
                });
            }
            modelBuilder.Entity<Ban>().HasData(danhSachBan);

           // 4. Tài khoản quản trị, thu ngân & pha chế
            modelBuilder.Entity<TaiKhoan>().HasData(
                new TaiKhoan { MaTaiKhoan = 1, TenDangNhap = "admin", MatKhau = "123456", HoTen = "Quản lý cửa hàng", VaiTro = "Admin" },
                new TaiKhoan { MaTaiKhoan = 2, TenDangNhap = "thungan", MatKhau = "123456", HoTen = "Nhân viên Thu ngân", VaiTro = "ThuNgan" },
                new TaiKhoan { MaTaiKhoan = 3, TenDangNhap = "phache", MatKhau = "123456", HoTen = "Nhân viên Pha chế", VaiTro = "PhaChe" }
            );
        }
    }
}