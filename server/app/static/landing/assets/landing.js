/* FlyknitBuddy 产品页：语言切换、进场动画、打字效果、场景切换、下载信息。不依赖任何外部库。 */
(function () {
  'use strict'

  // 产品页单独部署到别的网站时，在 <html data-api="http://10.0.0.5:8000"> 里写上服务端地址；
  // 由服务端直接提供（http://服务器:8000/）时留空即可
  var API = (document.documentElement.getAttribute('data-api') || '').replace(/\/$/, '')

  // ---------- 文案：中文就是页面里写的，越南语和英语在这里 ----------
  var DICT = {
    vi: {
      'nav.features': 'Tính năng', 'nav.scenes': 'Ứng dụng', 'nav.experts': 'Chuyên gia', 'nav.security': 'Bảo mật', 'nav.faq': 'Hỏi đáp', 'nav.docs': 'Tài liệu', 'nav.download': 'Tải về',
      'hero.eyebrow': 'Trợ lý AI cho máy tính văn phòng nhà máy · 中文 / Tiếng Việt / English',
      'hero.title': 'Nói việc cần làm,<br /><span class="grad">phần còn lại để FlyknitBuddy lo</span>',
      'hero.lead': 'Sắp xếp tệp, phân tích Excel, viết email và báo cáo, dịch thuật, cài phần mềm, thao tác máy tính — chỉ cần nói bằng ngôn ngữ quen thuộc. Dữ liệu ở lại mạng nội bộ công ty, IT quản lý tập trung.',
      'hero.download': 'Tải bản Windows', 'hero.more': 'Xem nó làm được gì',
      'hero.b1': 'Windows 10 / 11', 'hero.b2': 'Triển khai trong mạng nội bộ', 'hero.b3': 'Đăng nhập một chạm bằng tài khoản domain',
      'float.f1t': 'Đã tạo Tổng hợp sản lượng tháng 9.xlsx', 'float.f1s': '3 xưởng · 30 ngày · có biểu đồ xu hướng',
      'float.f2s': 'Đã dịch sang tiếng Việt · giữ nguyên định dạng', 'float.f3t': 'Đã chặn lệnh nguy hiểm',
      'stats.s1': 'ngôn ngữ giao diện, chuyển đổi bất cứ lúc nào', 'stats.s2': 'chế độ: Làm việc, Trò chuyện, Dịch', 'stats.s3': 'dữ liệu nằm trên máy chủ nội bộ', 'stats.s4': 'tác vụ hẹn giờ, chạy cả sau giờ làm',
      'feat.kicker': 'Tính năng', 'feat.title': 'Một trợ lý, lo phần lớn việc vặt trong văn phòng',
      'feat.sub': 'Không cần học phần mềm mới, không cần viết công thức hay lệnh. Nói rõ điều bạn cần, nó tự chia bước, tự làm và giao kết quả cho bạn.',
      'feat.c1t': 'Làm việc: thao tác máy tính thay bạn', 'feat.c1p': 'Đọc ghi tệp, sắp xếp thư mục, chạy lệnh, mở phần mềm. Mỗi bước đều hiển thị rõ, tự sao lưu trước khi sửa, tệp xóa vào Thùng rác.',
      'feat.c2t': 'Excel / Word / PPT', 'feat.c2p': 'Tổng hợp báo cáo, vẽ biểu đồ, viết báo cáo tuần, làm slide thuyết trình. Tạo tệp trực tiếp trong thư mục bạn chọn.',
      'feat.c3t': 'Dịch Trung – Việt – Anh', 'feat.c3p': 'Dịch cả đoạn, cả tệp, giữ nguyên định dạng. Bảng thuật ngữ nhà máy giúp dùng từ thống nhất; chọn chữ rồi nhấn Ctrl+Alt+T để dịch ngay.',
      'feat.c4t': 'Chuyên gia', 'feat.c4p': 'Các chuyên gia AI do IT cấu hình cho sản xuất, QC, hành chính… hiểu quy trình và thuật ngữ, chọn một người rồi nói việc.',
      'feat.c5t': 'Thư viện', 'feat.c5p': 'Tệp đã dùng và đã tạo trong hội thoại được lưu tự động, phân loại theo ảnh, tài liệu, yêu thích; lần sau chỉ cần một câu là tìm thấy.',
      'feat.c6t': 'Kỹ năng & Kết nối', 'feat.c6p': 'Cài quy trình chuẩn từ thư viện kỹ năng của công ty; kết nối MES, ERP để AI tra dữ liệu và xử lý nghiệp vụ trực tiếp.',
      'feat.c7t': 'Tác vụ hẹn giờ', 'feat.c7p': 'Mỗi sáng tổng hợp sản lượng hôm qua, mỗi thứ Sáu làm báo cáo QC — đặt giờ, đến giờ tự chạy, xong thì báo cho bạn.',
      'feat.c8t': 'Càng dùng càng hiểu bạn', 'feat.c8p': 'Ghi nhớ thói quen và thông tin hay dùng; việc tương tự làm nhiều lần sẽ được đúc kết thành kỹ năng, lần sau nhanh và chuẩn hơn.',
      'agent.kicker': 'Chế độ Làm việc', 'agent.title': 'Từ một câu nói đến một bản báo cáo nộp được ngay',
      'agent.sub': 'Nó xem kỹ tệp, chia bước rồi làm từng bước. Khi cần động vào tệp quan trọng sẽ hỏi bạn trước; xong việc giao cả tệp và kết luận.',
      'agent.s1t': 'Nói việc cần làm', 'agent.s1p': '"Tổng hợp nhật ký tháng 9 trong D:\\日报 theo xưởng, rồi vẽ biểu đồ xu hướng"',
      'agent.s2t': 'Tự chia bước và làm', 'agent.s2p': 'Đọc 30 tệp nhật ký → tổng hợp theo xưởng → tạo Excel → vẽ biểu đồ',
      'agent.s3t': 'Kết quả trao tận tay', 'agent.s3p': 'Tệp lưu trong không gian làm việc, biểu đồ và kết luận hiện ngay trong hội thoại',
      'agent.win': 'Làm việc · Tổng hợp sản lượng tháng 9',
      'tr.kicker': 'Dịch thuật', 'tr.title': 'Trung, Việt, Anh — xưởng và văn phòng nói cùng một ngôn ngữ',
      'tr.sub': 'Thông báo, bảng phân ca, email, cả tệp Word và Excel đều dịch được. Nếu bản gốc đã là ngôn ngữ của bạn, tự đổi sang ngôn ngữ còn lại.',
      'tr.t1': 'Bảng thuật ngữ nhà máy giúp dùng từ chuyên nghiệp, thống nhất', 'tr.t2': 'Chọn chữ trong bất kỳ phần mềm nào, Ctrl+Alt+T là có bản dịch', 'tr.t3': 'Nhấp chuột phải vào tệp trong File Explorer → "Dịch bằng FlyknitBuddy"',
      'ex.kicker': 'Chuyên gia', 'ex.title': 'Chuyên gia nghiệp vụ của công ty, ai cũng gọi được',
      'ex.sub': 'IT cấu hình chuyên gia theo nghiệp vụ: cách làm việc, kiến thức, hệ thống được dùng — cấu hình một lần, cả công ty dùng. Nhân viên mới cũng làm việc như người có kinh nghiệm.',
      'ex.c1': 'Phân tích sản xuất MES', 'ex.c2': 'Phân tích dữ liệu QC', 'ex.c3': 'Lập kế hoạch sản xuất', 'ex.c4': 'Vận hành IT', 'ex.c5': 'Hướng dẫn ERP', 'ex.c6': 'Trợ lý báo cáo', 'ex.win': 'Chuyên gia',
      'sc.kicker': 'Ứng dụng', 'sc.title': 'Vị trí nào cũng có chỗ dùng', 'sc.sub': 'Chọn một vị trí để xem mọi người thường nhờ nó làm gì.',
      'sc.prod': 'Sản xuất', 'sc.qc': 'QC', 'sc.office': 'Hành chính / Nhân sự', 'sc.buy': 'Mua hàng / Kinh doanh', 'sc.it': 'IT',
      'sc.p1': 'Tổng hợp nhật ký sản lượng hôm qua của ba xưởng thành một bảng, đánh dấu chuyền chưa đạt',
      'sc.p2': 'Dựa vào hạn giao đơn tuần sau, lập bản nháp kế hoạch sản xuất cho từng chuyền',
      'sc.p3': 'Mỗi sáng 8 giờ đưa sản lượng và thời gian dừng máy hôm qua vào thư viện của tôi',
      'sc.q1': 'Phân tích dữ liệu QC tháng 9, vẽ biểu đồ Pareto theo loại lỗi',
      'sc.q2': 'Dịch khiếu nại khách hàng này sang tiếng Trung và soạn bản nháp báo cáo 8D',
      'sc.q3': 'Mỗi chiều thứ Sáu tạo báo cáo QC tuần, lưu vào D:\\报表',
      'sc.o1': 'Dịch thông báo này sang tiếng Việt, dàn trang thành tệp Word để in dán',
      'sc.o2': 'Sắp xếp bảng chấm công tháng này, thống kê giờ tăng ca của từng bộ phận',
      'sc.o3': 'Tổng hợp mấy bản ghi cuộc họp này thành biên bản, liệt kê việc cần làm và người phụ trách',
      'sc.b1': 'Viết email tiếng Anh hỏi nhà cung cấp có thể giao vải tháng 10 sớm một tuần không',
      'sc.b2': 'So sánh ba bảng báo giá này: đơn giá, thời gian giao, điều kiện thanh toán',
      'sc.b3': 'Từ dữ liệu đơn hàng này làm một bộ slide báo cáo quý',
      'sc.i1': 'Máy in không kết nối được, kiểm tra giúp tôi lỗi gì',
      'sc.i2': 'Cài ERP client từ ổ chia sẻ, cài xong thì mở lên',
      'sc.i3': 'Ổ C sắp đầy, xem tệp lớn nào có thể dọn (liệt kê trước, đừng xóa)',
      'lib.kicker': 'Thư viện', 'lib.title': 'Những gì đã làm, đều ở đây', 'lib.win': 'Thư viện',
      'lib.sub': 'Tệp gửi cho AI, báo cáo và tài liệu nó tạo, ảnh chụp màn hình đều được lưu tự động. Xem theo yêu thích, thư mục, hình ảnh, hoặc nói thẳng "sửa lại bảng sản lượng tuần trước".',
      'hand.kicker': 'Luôn trong tầm tay', 'hand.title': 'Không cần chuyển cửa sổ, ở đâu cũng gọi được',
      'hand.c1t': 'Quả bóng nổi', 'hand.c1p': 'Nhấp để mở, kéo tệp thả vào bóng là gửi cho AI; nhấp chuột phải có cửa sổ trò chuyện nhỏ, dịch nhanh, hỏi bằng ảnh chụp.',
      'hand.c2t': 'Dịch nhanh', 'hand.c2p': 'Chọn chữ trong bất kỳ phần mềm nào, nhấn <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd>, bản dịch hiện cạnh con trỏ.',
      'hand.c3t': 'Hỏi bằng ảnh chụp', 'hand.c3p': 'Nhấn <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>S</kbd>, khoanh vùng lỗi hay bảng biểu khó hiểu trên màn hình rồi hỏi ngay.',
      'hand.c4t': 'Menu chuột phải', 'hand.c4p': 'Nhấp chuột phải vào tệp: "Hỏi / Tóm tắt / Dịch bằng FlyknitBuddy"; trong thư mục: "Làm việc ở đây".',
      'sec.kicker': 'An toàn, kiểm soát được', 'sec.title': 'Làm được việc, và tuân thủ quy tắc',
      'sec.sub': 'AI có thể thao tác máy tính nên lớp nào cũng có hàng rào bảo vệ. Quy tắc do IT cấu hình tập trung, áp dụng ngay cho mọi máy.',
      'sec.c1t': 'Dữ liệu không ra khỏi nhà máy', 'sec.c1p': 'Máy chủ và cổng mô hình đặt trong mạng nội bộ; hội thoại, tệp, ghi nhớ nằm trên máy chủ công ty và máy nhân viên.',
      'sec.c2t': 'Cách ly không gian làm việc', 'sec.c2p': 'Mặc định chỉ đọc ghi trong thư mục bạn chọn, ra ngoài phải hỏi bạn; truy cập mạng theo danh sách cho phép.',
      'sec.c3t': 'Chặn lệnh nguy hiểm', 'sec.c3p': 'Định dạng ổ, xóa hàng loạt, sửa registry… bị chặn ngay; thao tác quan trọng phải được bạn xác nhận.',
      'sec.c4t': 'Sửa sai vẫn khôi phục được', 'sec.c4p': 'Tự sao lưu trước khi sửa tệp, tệp xóa vào Thùng rác; thay đổi của mỗi lượt đều so sánh được và khôi phục chỉ một chạm.',
      'sec.c5t': 'Ghi lại mọi thao tác', 'sec.c5p': 'Mỗi lần chạy lệnh, ghi tệp, bị chặn đều vào nhật ký kiểm tra; nhân viên tự xem được, IT tra cứu được.',
      'sec.c6t': 'IT quản lý tập trung', 'sec.c6p': 'Mô hình, hạn mức, chuyên gia, kỹ năng, chính sách bảo mật cấu hình một chỗ; phiên bản mới tự cập nhật, không cần cài từng máy.',
      'dl.title': 'Bắt đầu dùng FlyknitBuddy ngay', 'dl.sub': 'Cài xong đăng nhập một chạm bằng tài khoản domain công ty, không cần nhập địa chỉ máy chủ.',
      'dl.exe': 'Tải bộ cài (.exe)', 'dl.zip': 'Bản không cần cài (.zip)', 'dl.checking': 'Đang kiểm tra phiên bản mới nhất…',
      'dl.closed': 'Chưa mở tải về. Vui lòng liên hệ phòng IT để nhận bộ cài.',
      'dl.oldos': 'Máy này có vẻ đang dùng Windows 7 / 8 — FlyknitBuddy không hỗ trợ, cần Windows 10 1809 trở lên hoặc Windows 11. Bạn vẫn có thể tải về để cài trên máy Win10 / 11.',
      'dl.s1': 'Tải và chạy bộ cài', 'dl.s2': 'Đăng nhập một chạm bằng tài khoản domain', 'dl.s3': 'Nhấp quả bóng nổi góc phải dưới và nói việc cần làm',
      'dl.req': 'Yêu cầu: Windows 10 / 11 (64-bit) · cần kết nối mạng nội bộ công ty · bộ cài cần quyền quản trị; nếu không có quyền, dùng bản không cần cài',
      'dl.version': 'Phiên bản mới nhất {v} · {size} · phát hành {date}',
      'hero.downloadMac': 'Tải bản Mac', 'hero.b1mac': 'Windows 10 / 11 · macOS 12+',
      'dl.subMac': 'Trên Mac: nhấp đúp tệp kích hoạt, chạm vân tay là đăng nhập xong, không cần nhập địa chỉ máy chủ.',
      'dl.macTitle': 'Bản Mac', 'dl.macArm': 'Tải bản Mac (chip Apple)', 'dl.macIntel': 'Tải bản Mac (Intel)',
      'dl.macChip': 'Không biết máy dùng chip gì? Bấm menu Apple ở góc trên bên trái → «Giới thiệu về máy Mac này»: thấy M1, M2, M3, M4… là chip Apple, thấy Intel thì chọn Intel.',
      'dl.macVersion': 'Bản Mac {v}',
      'dl.m1': 'Giải nén, kéo FlyknitBuddy vào «Ứng dụng»', 'dl.m2': 'Nhấp đúp tệp «双击开通» bên cạnh', 'dl.m3': 'Chạm vân tay (hoặc nhập mật khẩu máy) là đăng nhập xong',
      'dl.reqMac': 'Mac: macOS 12 trở lên · cần kết nối mạng nội bộ công ty · không cần quyền quản trị; lần đầu mở cần vào «Cài đặt hệ thống → Quyền riêng tư & Bảo mật» bấm «Vẫn mở»',
      'faq.q9': 'Mac báo «không thể mở» hoặc «không thể xác minh nhà phát triển» thì làm sao?', 'faq.a9': 'Lần đầu mở, macOS sẽ chặn một lần. Mở «Cài đặt hệ thống → Quyền riêng tư & Bảo mật», kéo xuống tới FlyknitBuddy, bấm «Vẫn mở» và nhập mật khẩu máy, sau đó sẽ không hỏi nữa. Nếu nhấp đúp «双击开通» mà máy hỏi chọn ứng dụng để mở, hãy kéo FlyknitBuddy vào «Ứng dụng» và mở nó một lần rồi thử lại.',
      'faq.kicker': 'Hỏi đáp', 'faq.title': 'Có thể bạn muốn biết',
      'faq.q1': 'Có mất phí không? Có phải tự đăng ký tài khoản không?', 'faq.a1': 'Không. FlyknitBuddy là công cụ nội bộ, cài xong đăng nhập bằng tài khoản domain công ty. Mỗi ngày có hạn mức sử dụng, dùng hết có thể liên hệ IT để điều chỉnh.',
      'faq.q2': 'Hội thoại và tệp của tôi có bị người khác xem không?', 'faq.a2': 'Hội thoại và tệp lưu trên máy của bạn và máy chủ nội bộ, không gửi ra ngoài công ty. Theo quy định công ty, IT có thể tra cứu nhật ký kiểm tra khi cần.',
      'faq.q3': 'AI có xóa nhầm tệp của tôi không?', 'faq.a3': 'Mặc định chỉ thao tác trong không gian làm việc bạn chọn; tệp xóa vào Thùng rác, sửa tệp có sao lưu trước; thao tác nguy hiểm bị chặn, thao tác quan trọng hỏi bạn trước.',
      'faq.q4': 'Không có quyền quản trị có cài được không?', 'faq.a4': 'Được, tải bản không cần cài (.zip), giải nén rồi chạy FlyknitBuddy.exe. Bộ cài (.exe) cần quyền quản trị và sẽ tự cập nhật sau khi cài.',
      'faq.q5': 'Hỗ trợ những ngôn ngữ nào?', 'faq.a5': 'Giao diện có tiếng Trung, tiếng Việt, tiếng Anh, đổi bất cứ lúc nào trong Cài đặt. Hỏi bằng ngôn ngữ nào thì trả lời bằng ngôn ngữ đó.',
      'faq.q6': 'Gặp sự cố thì hỏi ai?', 'faq.a6': 'Nhấn "Phản hồi" trong chương trình để gửi vấn đề và ảnh chụp cho IT, hoặc liên hệ phòng Công nghệ thông tin.',
      'nav.new': 'Tính năng mới', 'nav.mobile': 'App điện thoại', 'hero.b4': 'Có App Android đi kèm',
      'new.kicker': 'Khả năng làm việc', 'new.tag': 'Mới', 'new.title': 'Giao việc lớn yên tâm, làm gì cũng rõ ràng',
      'new.sub': 'Chạy liên tục hàng trăm bước, trong lúc làm có thể nói thêm, tạm dừng, xem thay đổi, làm xong khôi phục chỉ một chạm.',
      'new.c1t': 'Việc dài & Trung tâm tác vụ', 'new.c1p': 'Việc hàng trăm bước tự làm tiếp; tắt chương trình hay khởi động lại máy, quay lại nhấn "Làm tiếp" là chạy tiếp từ chỗ dừng. Xem tiến độ ngay ở Trung tâm tác vụ.',
      'new.c2t': 'Nói thêm bất cứ lúc nào', 'new.c2p': 'Không cần chờ làm xong: bổ sung yêu cầu là nó tiếp nhận ngay; cũng có thể ngắt, xếp hàng hoặc tạm dừng.',
      'new.c3t': 'Xem thay đổi, khôi phục một chạm', 'new.c3p': 'Liệt kê tệp đã sửa trong mỗi lượt, Excel so sánh đến từng ô; nhấn một dòng để ghi ý kiến cho AI sửa, không vừa ý thì khôi phục.',
      'new.c4t': 'Hỏi nhanh bên lề', 'new.c4p': 'Đang làm việc vẫn hỏi được bên cạnh bằng <kbd>Ctrl</kbd>+<kbd>;</kbd>, không làm gián đoạn việc đang làm.',
      'new.c5t': 'Trình duyệt AI', 'new.c5p': 'Mở ERP, OA và các trang nội bộ trong cửa sổ trình duyệt bạn nhìn thấy được, tra dữ liệu, điền biểu mẫu; hỏi bạn trước khi gửi, mật khẩu do bạn tự nhập.',
      'new.c6t': 'Tìm kiếm web & Suy nghĩ sâu', 'new.c6p': 'Khi trò chuyện bật "Tìm web" để tra thông tin mới nhất kèm nguồn; câu khó thì bật "Suy nghĩ sâu".',
      'new.c7t': 'Terminal', 'new.c7p': 'Mọi lệnh AI chạy và kết quả hiện trực tiếp bên phải; khi gỡ lỗi, máy chủ phát triển chạy nền và bạn có thể dừng bất cứ lúc nào.',
      'new.c8t': 'Đề xuất việc mới', 'new.c8p': 'Phát hiện vấn đề khác trong lúc làm, nó không tự mở rộng phạm vi mà đưa bạn một thẻ, nhấn để mở việc mới.',
      'long.kicker': 'Trung tâm tác vụ', 'long.title': 'Giao một việc lớn rồi cứ để nó chạy',
      'long.sub': 'Sắp xếp hàng trăm tệp, sửa hàng loạt báo cáo — bật "Việc dài" rồi giao cho nó. Mỗi bước được lưu ngay; việc đang chạy, chưa xong lần trước và vừa xong đều ở Trung tâm tác vụ.',
      'long.t1': 'Kế hoạch bên phải được đánh dấu từng bước, làm đến đâu thấy ngay', 'long.t2': 'Có thể tạm dừng, tiếp tục, dừng hẳn; xem tiến độ cả trên điện thoại', 'long.t3': 'Mất điện, tắt máy đột ngột: nhấn "Làm tiếp" từ chỗ dừng, không làm lại', 'long.win': 'Trung tâm tác vụ',
      'rev.kicker': 'So sánh thay đổi', 'rev.title': 'Nó sửa gì, bạn quyết định', 'rev.sub': 'Tệp bị sửa trong mỗi lượt đều được ghi lại. Văn bản so sánh từng dòng, Excel chỉ rõ ô nào đổi và giá trị cũ là bao nhiêu.',
      'rev.t1': 'Nhấn một dòng, một ô để ghi ý kiến, AI sửa tiếp theo ý kiến', 'rev.t2': 'Khôi phục tất cả hoặc chỉ tệp đã chọn, bản trước khi khôi phục cũng được sao lưu', 'rev.t3': 'Các thẻ "Thay đổi", "Terminal", "Kế hoạch" bên phải, quá trình minh bạch', 'rev.win': 'Các tệp đã sửa trong lượt này',
      'term.kicker': 'Cho đồng nghiệp kỹ thuật', 'term.title': 'Gỡ lỗi chương trình, tra hệ thống web — cũng giao được',
      'term.sub': 'Lệnh AI chạy và kết quả hiện trực tiếp trong "Terminal" bên phải; khi gỡ lỗi, máy chủ phát triển chạy nền, sửa code xong nó tự xem log và kiểm tra lại. Hệ thống web nội bộ thì giao cho Trình duyệt AI.',
      'term.t1': 'Lệnh nền và Trình duyệt AI do IT bật trong trang quản trị, mặc định tắt', 'term.t2': 'Lệnh vẫn chịu quyền hạn và quy tắc chặn, có thể nhấn "Dừng" bất cứ lúc nào', 'term.win': 'Làm việc · Terminal',
      'mob.kicker': 'App điện thoại', 'mob.title': 'Không ngồi trước máy tính, việc vẫn chạy',
      'mob.sub': 'Cài FlyknitBuddy trên điện thoại Android (kể cả PDA), quét mã QR trên máy tính của bạn là liên kết xong. Ở xưởng hay phòng họp, dùng điện thoại để máy tính văn phòng làm việc.',
      'mob.f1t': 'Điều khiển máy tính làm việc', 'mob.f1p': 'Nói một câu trên điện thoại, máy tính thực hiện; tiến độ đẩy về điện thoại theo thời gian thực, xong thì báo bạn',
      'mob.f2t': 'Xác nhận trên điện thoại', 'mob.f2p': 'Thao tác cần bạn đồng ý được gửi đến điện thoại, cho phép hay từ chối, không cần về chỗ ngồi',
      'mob.f3t': 'Trò chuyện, dịch, tìm web', 'mob.f3p': 'Hỏi nhanh, dịch Trung–Việt–Anh, tra thông tin trên mạng, chụp ảnh hoặc chọn ảnh để hỏi',
      'mob.f4t': 'Quét mã liên kết, không cần đăng nhập', 'mob.f4p': 'Máy tính vào "Cài đặt → Điện thoại" hiện mã QR, quét bằng camera hoặc súng quét là xong; giao diện Trung, Việt, Anh',
      'mob.scan': 'Quét mã bằng điện thoại để tải', 'mob.checking': 'Đang kiểm tra phiên bản mới nhất…', 'mob.apk': 'Tải App Android (.apk)',
      'mob.hint': 'Điện thoại cần kết nối Wi-Fi công ty; lần đầu cài cần cho phép "Cài ứng dụng không rõ nguồn".',
      'mob.version': 'Phiên bản {v} · {size}', 'mob.closed': 'App điện thoại chưa mở tải. Vui lòng liên hệ phòng IT.',
      'mob.mode': 'Làm việc', 'mob.ask': 'Tổng hợp nhật ký sản lượng hôm nay của 3 xưởng thành bảng, gửi tôi xem',
      'mob.running': 'Máy tính đang làm · bước 3/4', 'mob.s1': 'Đọc nhật ký của 3 xưởng', 'mob.s2': 'Tổng hợp sản lượng và tỷ lệ đạt theo xưởng', 'mob.s3': 'Tạo Tổng hợp sản lượng hôm nay.xlsx', 'mob.s4': 'Đánh dấu dây chuyền không đạt',
      'mob.apt': 'Cần bạn xác nhận', 'mob.apd': 'Ghi đè D:\\报表\\今日产量汇总.xlsx', 'mob.allow': 'Cho phép', 'mob.deny': 'Từ chối', 'mob.input': 'Nói tiếp…',
      'dl.phone': 'Còn có App Android: quét mã để tải',
      'faq.q7': 'Cài và dùng App điện thoại thế nào?', 'faq.a7': 'Kết nối Wi-Fi công ty, quét mã QR ở mục "App điện thoại" trên trang này để tải và cài (hiện chỉ có bản Android). Mở App, trên máy tính của bạn vào "Cài đặt → Điện thoại" để hiện mã QR, dùng App quét là liên kết xong, không cần đăng nhập thêm.',
      'faq.q8': 'Đang làm dở thì tắt máy, phải làm sao?', 'faq.a8': 'Mỗi bước đều được lưu ngay. Mở lại, vào "Trung tâm tác vụ → Chưa xong lần trước" nhấn "Làm tiếp"; nó kiểm tra đã làm đến đâu rồi tiếp tục, phần đã làm không phải làm lại.',
      'foot.tag': 'Trợ lý AI cho máy tính văn phòng nhà máy',

      'nav.changelog': 'Nhật ký cập nhật',
      'lt.kicker': 'Mới ra mắt', 'lt.title': 'Liên tục nâng cấp, tính năng mới ra mắt đều đặn',
      'lt.sub': 'Ứng dụng tự cập nhật, không cần cài lại. Dưới đây là những gì ra mắt trong tháng gần đây; xem đầy đủ ở "Nhật ký cập nhật" bên dưới.',
      'lt.c1t': 'Chế độ lập trình', 'lt.c1p': 'Viết code ngay trong FlyknitBuddy như dùng VS Code: so sánh thay đổi của AI theo thời gian thực, tự sửa, tìm kiếm toàn dự án, commit Git.',
      'lt.c2t': 'Dự án', 'lt.c2p': 'Biến một thư mục thành dự án, ghi rõ mục tiêu và hướng dẫn, quay lại làm tiếp bất cứ lúc nào; có thể gắn thư mục tham khảo chỉ đọc.',
      'lt.c3t': 'Thao tác phần mềm cũ', 'lt.c3p': 'Các phần mềm ERP, WMS không có bản web, AI vẫn tra cứu, điền và lật trang giúp bạn; chỉ thao tác phần mềm IT cho phép, nhấn Esc là dừng ngay.',
      'lt.c4t': 'Chế độ nhóm', 'lt.c4p': 'Vài chuyên gia lập thành nhóm, trưởng nhóm phân việc, cùng làm; xem tiến độ trên bảng và nhận báo cáo tổng hợp cuối cùng.',
      'lt.c5t': 'Chia sẻ cuộc trò chuyện', 'lt.c5p': 'Chia sẻ một đoạn hội thoại cho đồng nghiệp: họ nhận thông báo, xem được trên điện thoại; kèm tệp đính kèm, hoặc tạo một ảnh dài.',
      'lt.c6t': 'Python / Node cấp sẵn', 'lt.c6p': 'IT tải lên một lần, mọi máy tự có sẵn; AI viết script xử lý bảng tính chạy được ngay, không còn báo "máy chưa cài Python".',
      'lt.c7t': 'Đọc to câu trả lời', 'lt.c7p': 'Đọc to câu trả lời bằng giọng có sẵn trên máy, tự nhận tiếng Trung, tiếng Việt, tiếng Anh; không cần mạng, không tốn hạn mức — vừa nghe vừa làm việc.',
      'lt.c8t': 'Tắt máy vẫn có báo cáo', 'lt.c8p': 'Báo cáo định kỳ giao cho máy luôn bật làm; máy nhân viên tắt vẫn tạo bình thường, kết quả gửi vào Trung tâm tin nhắn.',
      'sec.c7t': 'Thông tin nhạy cảm không đưa cho mô hình', 'sec.c7p': 'Họ tên, mã NV, số điện thoại, mã mẫu, số hợp đồng, khóa bí mật được đổi thành mã thay thế trước khi gửi cho mô hình và đổi lại khi trả lời; từ điển doanh nghiệp do IT tự quản lý.',
      'sec.c8t': 'Nhật ký kiểm tra chống sửa đổi', 'sec.c8p': 'Mỗi bản ghi thao tác nối với bản ghi trước; sửa, xóa hay chèn bất kỳ bản ghi nào đều bị phát hiện, kiểm tra toàn vẹn bằng một nút.',
      'sec.c9t': 'Quản lý theo phòng ban', 'sec.c9p': 'Kỹ năng, chuyên gia, kết nối và thiết lập bảo mật có thể cấu hình theo toàn nhà máy, phòng ban hoặc từng máy — ai dùng được gì đều rõ ràng.',
      'cl.kicker': 'Nhật ký cập nhật', 'cl.title': 'Chúng tôi luôn bảo trì và nâng cấp', 'cl.sub': 'Ứng dụng tự cập nhật lên bản mới nhất; mỗi lần cập nhật đều được ghi lại ở đây.',
      'cl.d1': 'Tháng 12/2026',
      'cl.d1k': 'Nâng cấp Ghi biên bản: phân biệt «tôi / bên kia», dịch trực tiếp, mẫu biên bản và phân đoạn, nghe lại bản ghi, nhắc khi họp, Ctrl+Alt+R để bắt đầu nhanh',
      'cl.d1j': 'Biên bản ghi âm: vừa họp vừa chuyển lời nói thành chữ, kết thúc AI tự soạn biên bản và việc cần làm, hỗ trợ Trung, Việt, Anh',
      'cl.d1i': 'Thêm nút «Tạo ảnh» ở trang chủ và ô nhập; đọc to có thể dùng giọng đọc trực tuyến (Alibaba Bailian), tự nhiên hơn',
      'cl.d1h': 'Kho kỹ năng: duyệt theo nhóm, tìm kiếm, cài cả bộ kỹ năng theo vị trí công việc bằng một cú nhấp; sửa ảnh và xử lý ảnh hàng loạt (đổi kích thước, nén, đóng dấu, ghép ảnh)',
      'cl.d1g': 'Tạo ảnh ngay trong chế độ Làm việc: ảnh chụp, ảnh hiệu ứng dùng AI vẽ ảnh (kết nối Alibaba Bailian); áp phích, thông báo, biểu đồ được dàn trang rồi xuất thành ảnh, chữ luôn chính xác',
      'cl.d1a': 'IT có thể cấp sẵn Python, Node.js, Git cho mọi máy; AI viết script xử lý dữ liệu không còn vướng "chưa cài"',
      'cl.d1b': 'Bảo vệ thông tin nhạy cảm: từ điển doanh nghiệp và quy tắc phát hiện, nhắc trước khi gửi những gì sẽ được thay; nhân viên tự thêm từ cần bảo vệ',
      'cl.d1c': 'Nhật ký kiểm tra chống sửa đổi, kiểm tra toàn vẹn bằng một nút',
      'cl.d1d': 'Thao tác phần mềm cũ an toàn hơn: nhấn Esc dừng ngay, kiểm tra vị trí con trỏ trước khi gõ',
      'cl.d1e': 'Chia sẻ cuộc trò chuyện: gửi thông báo, xem trên điện thoại, kèm tệp, tạo ảnh dài; câu trả lời có thể đọc to',
      'cl.d1f': 'Các việc nền như nén hội thoại dài, tổng kết có thể dùng mô hình tiết kiệm hơn',
      'cl.d2': 'Tháng 11/2026',
      'cl.d2a': 'Chế độ lập trình: viết code như VS Code, tìm kiếm toàn dự án, Git, dịch vụ ngôn ngữ (nhảy tới định nghĩa, chẩn đoán)',
      'cl.d2b': 'Dự án: biến thư mục thành dự án, quay lại làm tiếp bất cứ lúc nào; gắn thư mục tham khảo chỉ đọc',
      'cl.d2c': 'AI thao tác được phần mềm cũ không có bản web (ERP, WMS)',
      'cl.d2d': 'Chế độ nhóm: nhiều chuyên gia chia việc, xem tiến độ trên bảng',
      'cl.d2e': 'Báo cáo định kỳ giao cho máy luôn bật, máy nhân viên tắt vẫn có báo cáo',
      'cl.d2f': 'Chuyển máy bằng gói di chuyển; ít hỏi xác nhận hơn (thư mục riêng cho AI, ủy quyền trước cho tác vụ định kỳ); xem trước video, âm thanh',
      'cl.more': 'Xem toàn bộ nhật ký cập nhật →',
    },
    en: {
      'nav.features': 'Features', 'nav.scenes': 'Use cases', 'nav.experts': 'Experts', 'nav.security': 'Security', 'nav.faq': 'FAQ', 'nav.docs': 'Docs', 'nav.download': 'Download',
      'hero.eyebrow': 'The AI assistant for factory office PCs · 中文 / Tiếng Việt / English',
      'hero.title': 'Say what needs doing.<br /><span class="grad">FlyknitBuddy handles the rest.</span>',
      'hero.lead': 'Organize files, analyze Excel, write emails and reports, translate, install software and operate your PC — just ask in the language you use every day. Your data stays on the company network, managed by IT.',
      'hero.download': 'Download for Windows', 'hero.more': 'See what it can do',
      'hero.b1': 'Windows 10 / 11', 'hero.b2': 'Runs on the company intranet', 'hero.b3': 'One-click domain sign-in',
      'float.f1t': 'Created September output summary.xlsx', 'float.f1s': '3 workshops · 30 days · with trend chart',
      'float.f2s': 'Translated to Vietnamese · formatting kept', 'float.f3t': 'Dangerous command blocked',
      'stats.s1': 'interface languages, switch anytime', 'stats.s2': 'modes: Agent, Chat, Translate', 'stats.s3': 'of data stays on internal servers', 'stats.s4': 'scheduled tasks, even after hours',
      'feat.kicker': 'Features', 'feat.title': 'One assistant for most of the busywork in the office',
      'feat.sub': 'No new software to learn, no formulas or commands to write. Say what you need and it plans the steps, does the work and hands you the result.',
      'feat.c1t': 'Agent: works your PC for you', 'feat.c1p': 'Reads and writes files, organizes folders, runs commands and opens apps. Every step is visible, files are backed up before edits and deletions go to the Recycle Bin.',
      'feat.c2t': 'Excel / Word / PPT', 'feat.c2p': 'Summarize reports, draw charts, write weekly reports and build slide decks — saved straight to the folder you choose.',
      'feat.c3t': 'Chinese ⇄ Vietnamese ⇄ English', 'feat.c3p': 'Translate passages or whole files with formatting intact. A factory glossary keeps terms consistent; select text and press Ctrl+Alt+T to translate in place.',
      'feat.c4t': 'Experts', 'feat.c4p': 'AI experts configured by IT for production, QC, admin and more. They know the processes and terms — pick one and describe the job.',
      'feat.c5t': 'Library', 'feat.c5p': 'Files you send and files it creates are saved automatically, sorted by images, documents and favorites, so one sentence brings them back.',
      'feat.c6t': 'Skills & connectors', 'feat.c6p': 'Install standard procedures from the company skill library; connect MES, ERP and other systems so the AI can query data and get work done.',
      'feat.c7t': 'Scheduled tasks', 'feat.c7p': 'Summarize yesterday\u2019s output every morning, produce the QC report every Friday — set a time and it runs and notifies you.',
      'feat.c8t': 'Learns how you work', 'feat.c8p': 'Remembers your preferences and common details; tasks it has done well become reusable skills, faster and more accurate next time.',
      'agent.kicker': 'Agent mode', 'agent.title': 'From one sentence to a report you can hand in',
      'agent.sub': 'It inspects the files, plans the steps and works through them. It asks before touching anything important and delivers both the files and the conclusions.',
      'agent.s1t': 'Describe the job', 'agent.s1p': '"Summarize September\u2019s daily reports in D:\\日报 by workshop and draw a trend chart"',
      'agent.s2t': 'It plans and does the work', 'agent.s2p': 'Read 30 daily reports → total by workshop → build the Excel file → draw the chart',
      'agent.s3t': 'Results in your hands', 'agent.s3p': 'Files are saved in your workspace; the chart and summary appear right in the chat',
      'agent.win': 'Agent · September output summary',
      'tr.kicker': 'Translation', 'tr.title': 'Chinese, Vietnamese, English — the shop floor and the office finally speak the same language',
      'tr.sub': 'Notices, shift rosters, emails and entire Word or Excel files. If the source is already in your language, it switches to the other one.',
      'tr.t1': 'Factory glossary for consistent, professional wording', 'tr.t2': 'Select text in any app and press Ctrl+Alt+T for an instant translation', 'tr.t3': 'Right-click a file in File Explorer → "Translate with FlyknitBuddy"',
      'ex.kicker': 'Experts', 'ex.title': 'Your company\u2019s domain experts, on call for everyone',
      'ex.sub': 'IT configures experts per business area — how they work, what they know, which systems they may use. Set up once, used by everyone; new hires work like veterans.',
      'ex.c1': 'MES production analysis', 'ex.c2': 'QC data analysis', 'ex.c3': 'Production scheduling', 'ex.c4': 'IT support', 'ex.c5': 'ERP how-to', 'ex.c6': 'Report assistant', 'ex.win': 'Experts',
      'sc.kicker': 'Use cases', 'sc.title': 'Useful in every role', 'sc.sub': 'Pick a role to see what people ask it to do.',
      'sc.prod': 'Production', 'sc.qc': 'Quality', 'sc.office': 'Admin / HR', 'sc.buy': 'Purchasing / Sales', 'sc.it': 'IT',
      'sc.p1': 'Combine yesterday\u2019s output reports from the three workshops into one table and flag lines below target',
      'sc.p2': 'Draft a production plan for each line based on next week\u2019s order due dates',
      'sc.p3': 'Every morning at 8, put yesterday\u2019s output and machine downtime in my library',
      'sc.q1': 'Analyze September\u2019s QC data and draw a Pareto chart by defect type',
      'sc.q2': 'Translate this customer complaint into Chinese and draft an 8D report',
      'sc.q3': 'Every Friday afternoon, generate the weekly QC report and save it to D:\\报表',
      'sc.o1': 'Translate this notice into Vietnamese and lay it out as a printable Word document',
      'sc.o2': 'Tidy up this month\u2019s attendance sheet and total overtime hours by department',
      'sc.o3': 'Turn these meeting notes into minutes with action items and owners',
      'sc.b1': 'Write an English email asking the supplier whether October\u2019s fabric can ship a week earlier',
      'sc.b2': 'Compare these three quotations: unit price, lead time and payment terms',
      'sc.b3': 'Build a quarterly review deck from this order data',
      'sc.i1': 'The printer won\u2019t connect — help me find out why',
      'sc.i2': 'Install the ERP client from the shared drive and open it',
      'sc.i3': 'Drive C is almost full — list the large files that could be cleaned up (don\u2019t delete yet)',
      'lib.kicker': 'Library', 'lib.title': 'Everything you\u2019ve made, in one place', 'lib.win': 'Library',
      'lib.sub': 'Attachments you send, reports and documents it creates, and screenshots are filed automatically. Browse favorites, folders or images — or just say "update last week\u2019s output sheet".',
      'hand.kicker': 'Always at hand', 'hand.title': 'No window switching — call it from anywhere',
      'hand.c1t': 'Floating ball', 'hand.c1p': 'Click to open, drop files on it to send them to the AI; right-click for the mini chat window, quick translate and screenshot questions.',
      'hand.c2t': 'Quick translate', 'hand.c2p': 'Select text in any app and press <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>T</kbd> — the translation pops up by your cursor.',
      'hand.c3t': 'Ask with a screenshot', 'hand.c3p': 'Press <kbd>Ctrl</kbd>+<kbd>Alt</kbd>+<kbd>S</kbd>, select a confusing error or table on screen and ask about it.',
      'hand.c4t': 'Right-click menu', 'hand.c4p': 'Right-click a file to "Ask / Summarize / Translate with FlyknitBuddy", or a folder to "Work here".',
      'sec.kicker': 'Safe and in control', 'sec.title': 'Gets things done — and follows the rules',
      'sec.sub': 'Because the AI can operate a PC, every layer has guardrails. Rules are set centrally by IT and take effect on every PC immediately.',
      'sec.c1t': 'Data stays in the factory', 'sec.c1p': 'The server and model gateway run on the company network; chats, files and memories live on company servers and employee PCs.',
      'sec.c2t': 'Workspace isolation', 'sec.c2p': 'By default it only reads and writes inside the folder you choose and asks before going further; network access follows an allowlist.',
      'sec.c3t': 'Dangerous commands blocked', 'sec.c3p': 'Formatting drives, mass deletion, registry edits and the like are stopped outright; important actions need your confirmation.',
      'sec.c4t': 'Mistakes are reversible', 'sec.c4p': 'Files are backed up before edits and deletions go to the Recycle Bin; every round of changes can be reviewed and reverted in one click.',
      'sec.c5t': 'Full audit trail', 'sec.c5p': 'Every command, file write and block is logged — visible to the employee and searchable by IT.',
      'sec.c6t': 'Centrally managed by IT', 'sec.c6p': 'Models, quotas, experts, skills and security policy in one admin console; new versions roll out automatically.',
      'dl.title': 'Start using FlyknitBuddy today', 'dl.sub': 'Install it and sign in with your company domain account — no server address to type.',
      'dl.exe': 'Download installer (.exe)', 'dl.zip': 'Portable version (.zip)', 'dl.checking': 'Checking the latest version…',
      'dl.closed': 'Downloads aren\u2019t open yet. Please contact the IT department for the installer.',
      'dl.oldos': 'This PC looks like Windows 7 / 8, which FlyknitBuddy doesn\u2019t support — it needs Windows 10 1809 or later, or Windows 11. You can still download it and install it on a Windows 10 / 11 PC.',
      'dl.s1': 'Download and run the installer', 'dl.s2': 'Sign in with your domain account', 'dl.s3': 'Click the floating ball and say what you need',
      'dl.req': 'Requirements: Windows 10 / 11 (64-bit) · company network access · the installer needs administrator rights; use the portable version otherwise',
      'dl.version': 'Latest version {v} · {size} · released {date}',
      'hero.downloadMac': 'Download for Mac', 'hero.b1mac': 'Windows 10 / 11 · macOS 12+',
      'dl.subMac': 'On a Mac: double-click the setup file and touch the fingerprint sensor to sign in — no server address to type.',
      'dl.macTitle': 'Mac version', 'dl.macArm': 'Download for Mac (Apple chip)', 'dl.macIntel': 'Download for Mac (Intel)',
      'dl.macChip': 'Not sure which chip? Click the Apple menu at the top left → "About This Mac": M1, M2, M3, M4… means Apple chip; Intel means Intel.',
      'dl.macVersion': 'Mac version {v}',
      'dl.m1': 'Unzip and drag FlyknitBuddy into Applications', 'dl.m2': 'Double-click "双击开通" next to it', 'dl.m3': 'Touch the fingerprint sensor (or type your login password) and you’re in',
      'dl.reqMac': 'Mac: macOS 12 or later · company network access · no administrator rights needed; the first time, click "Open Anyway" in System Settings → Privacy & Security',
      'faq.q9': 'My Mac says the app "can’t be opened" or the developer "can’t be verified" — what now?', 'faq.a9': 'macOS stops the app once the first time. Open System Settings → Privacy & Security, scroll down to FlyknitBuddy, click "Open Anyway" and enter your login password; it won’t ask again. If double-clicking "双击开通" asks which app to open it with, drag FlyknitBuddy into Applications, open it once and try again.',
      'faq.kicker': 'FAQ', 'faq.title': 'Questions you may have',
      'faq.q1': 'Does it cost anything? Do I need to sign up?', 'faq.a1': 'No. FlyknitBuddy is an internal tool: install it and sign in with your company domain account. There is a daily usage quota; contact IT if you need more.',
      'faq.q2': 'Can others see my chats and files?', 'faq.a2': 'Chats and files are stored on your PC and the company\u2019s internal server and never leave the company. Under company policy, IT may review audit records when necessary.',
      'faq.q3': 'Could the AI delete my files by mistake?', 'faq.a3': 'By default it only works inside the workspace you choose; deleted files go to the Recycle Bin and edits are backed up first. Dangerous actions are blocked and important ones need your OK.',
      'faq.q4': 'Can I install it without administrator rights?', 'faq.a4': 'Yes — download the portable version (.zip), unzip it and run FlyknitBuddy.exe. The installer (.exe) needs administrator rights and keeps itself up to date.',
      'faq.q5': 'Which languages does it support?', 'faq.a5': 'The interface is available in Chinese, Vietnamese and English, switchable in Settings. It answers in the language you ask in.',
      'faq.q6': 'Who do I contact for help?', 'faq.a6': 'Click "Feedback" in the app to send the problem and a screenshot to IT, or contact the IT department.',
      'nav.new': 'What\u2019s new', 'nav.mobile': 'Phone app', 'hero.b4': 'Companion Android app',
      'new.kicker': 'Getting work done', 'new.tag': 'New', 'new.title': 'Hand over big jobs with confidence — and see exactly what was done',
      'new.sub': 'It can run hundreds of steps; you can chip in, pause or review changes while it works, and undo everything with one click.',
      'new.c1t': 'Long tasks & Task center', 'new.c1p': 'Jobs with hundreds of steps keep going on their own; if the app closes or the PC restarts, click "Resume" to pick up where it stopped. See progress at a glance in the Task center.',
      'new.c2t': 'Chip in any time', 'new.c2p': 'No need to wait: add a request and it picks it up right away — or interrupt, queue it, or pause.',
      'new.c3t': 'See every change, undo in one click', 'new.c3p': 'Each round lists the files it changed, with Excel compared cell by cell; click a line to leave a note for the AI, or revert if you don\u2019t like it.',
      'new.c4t': 'Quick side question', 'new.c4p': 'While a task runs, press <kbd>Ctrl</kbd>+<kbd>;</kbd> to ask something on the side without interrupting it.',
      'new.c5t': 'AI browser', 'new.c5p': 'Opens internal sites like ERP and OA in a browser window you can see, looks up data and fills in forms; asks before submitting, and you type passwords yourself.',
      'new.c6t': 'Web search & deep thinking', 'new.c6p': 'Turn on "Web" in Chat for up-to-date answers with sources; turn on "Deep thinking" for harder questions.',
      'new.c7t': 'Terminal', 'new.c7p': 'Every command the AI runs and its output show up live on the right; when debugging, dev servers run in the background and you can stop them any time.',
      'new.c8t': 'Suggested tasks', 'new.c8p': 'When it spots a problem outside the job, it doesn\u2019t widen the scope — it gives you a card to start a new task with one click.',
      'long.kicker': 'Task center', 'long.title': 'Hand over a big job and let it run',
      'long.sub': 'Sorting hundreds of files or batch-editing reports — turn on "Long task" and hand it over. Every step is saved as it goes; running, unfinished and recently finished tasks are all in the Task center.',
      'long.t1': 'The plan on the right is ticked off step by step', 'long.t2': 'Pause, resume or stop — and follow progress on your phone', 'long.t3': 'After an unexpected shutdown, "Resume" continues from where it stopped', 'long.win': 'Task center',
      'rev.kicker': 'Review changes', 'rev.title': 'You decide what it changed', 'rev.sub': 'Every file changed in a round is recorded. Text is compared line by line; Excel shows exactly which cells changed and what they were.',
      'rev.t1': 'Click a line or a cell to leave a note, and the AI keeps working from it', 'rev.t2': 'Revert everything or just the files you pick — the reverted version is backed up too', 'rev.t3': 'Changes, Terminal and Plan tabs on the right keep the process transparent', 'rev.win': 'Files changed in this round',
      'term.kicker': 'For technical staff', 'term.title': 'Debug programs and work web systems, too',
      'term.sub': 'Commands the AI runs and their output appear live in the Terminal on the right; when debugging, the dev server runs in the background and it reads the logs and checks again after each fix. Internal web systems go to the AI browser.',
      'term.t1': 'Background commands and the AI browser are switched on by IT, off by default', 'term.t2': 'Commands still follow the permission and blocking rules, and you can click Stop any time', 'term.win': 'Agent · Terminal',
      'mob.kicker': 'Phone app', 'mob.title': 'Away from your desk, work still gets done',
      'mob.sub': 'Install FlyknitBuddy on an Android phone (PDAs too) and scan the QR code on your PC to link them. From the workshop or a meeting room, have your office PC do the work.',
      'mob.f1t': 'Run tasks on your PC', 'mob.f1p': 'Say it on your phone and your PC does it; progress is pushed to the phone live, and you\u2019re notified when it\u2019s done',
      'mob.f2t': 'Approve on your phone', 'mob.f2p': 'Actions that need your OK arrive on the phone — allow or deny without walking back to your desk',
      'mob.f3t': 'Chat, translate, search the web', 'mob.f3p': 'Ask quick questions, translate between Chinese, Vietnamese and English, look things up online, or ask about a photo',
      'mob.f4t': 'Scan to link, no sign-in', 'mob.f4p': 'Your PC shows a QR code in Settings → Phone; scan it with the camera or a barcode scanner. Chinese, Vietnamese and English interface',
      'mob.scan': 'Scan with your phone to download', 'mob.checking': 'Checking the latest version…', 'mob.apk': 'Download Android app (.apk)',
      'mob.hint': 'Your phone must be on the company Wi-Fi; the first install asks you to allow "Install unknown apps".',
      'mob.version': 'Version {v} · {size}', 'mob.closed': 'The phone app isn\u2019t available for download yet. Please contact the IT department.',
      'mob.mode': 'Agent', 'mob.ask': 'Summarize today\u2019s output reports from the three workshops into a table and send it to me',
      'mob.running': 'Running on your PC · step 3/4', 'mob.s1': 'Read the reports from 3 workshops', 'mob.s2': 'Total output and attainment by workshop', 'mob.s3': 'Create Today\u2019s output summary.xlsx', 'mob.s4': 'Flag lines below target',
      'mob.apt': 'Needs your OK', 'mob.apd': 'Overwrite D:\\报表\\今日产量汇总.xlsx', 'mob.allow': 'Allow', 'mob.deny': 'Deny', 'mob.input': 'Keep talking…',
      'dl.phone': 'There\u2019s also an Android app: scan to download',
      'faq.q7': 'How do I install and use the phone app?', 'faq.a7': 'On the company Wi-Fi, scan the QR code in the "Phone app" section of this page to download and install it (Android only for now). Then on your PC open Settings → Phone to show a QR code and scan it with the app — no separate sign-in needed.',
      'faq.q8': 'What if the PC shuts down halfway through a task?', 'faq.a8': 'Every step is saved as it goes. Reopen the app, go to Task center → Unfinished and click "Resume"; it checks how far it got and carries on without redoing finished steps.',
      'foot.tag': 'The AI assistant for factory office PCs',

      'nav.changelog': 'Changelog',
      'lt.kicker': 'Just shipped', 'lt.title': 'Always improving — new features ship regularly',
      'lt.sub': 'The app updates itself; no reinstall needed. Here is what shipped this past month — see the full "Changelog" below.',
      'lt.c1t': 'Code mode', 'lt.c1p': 'Write code inside FlyknitBuddy like in VS Code: see the AI’s changes as a live diff, edit yourself, search the whole project and commit to Git.',
      'lt.c2t': 'Projects', 'lt.c2p': 'Turn a folder into a project with its goal and notes, and come back to it any time; attach read-only reference folders.',
      'lt.c3t': 'Works in legacy apps', 'lt.c3p': 'ERP and WMS clients with no web version? The AI can look things up, fill in forms and page through them — only in apps IT allows, and pressing Esc stops it at once.',
      'lt.c4t': 'Team mode', 'lt.c4p': 'Several experts form a team, a lead splits the work, they push ahead together; follow progress on a board and get one summary report.',
      'lt.c5t': 'Share conversations', 'lt.c5p': 'Share part of a conversation with colleagues: they get a notification and can read it on their phone; include attachments or turn it into one long image.',
      'lt.c6t': 'Python / Node provided', 'lt.c6p': 'IT uploads them once and every PC gets them; scripts the AI writes to process spreadsheets just run — no more "Python isn’t installed on this PC".',
      'lt.c7t': 'Read answers aloud', 'lt.c7p': 'Answers are read out with the voices already on your PC, detecting Chinese, Vietnamese or English; no internet, no quota — listen while you work.',
      'lt.c8t': 'Reports even when PCs are off', 'lt.c8p': 'Scheduled reports run on an always-on PC, so they still arrive when your own PC is off — results go to the message center.',
      'sec.c7t': 'Sensitive data stays away from the model', 'sec.c7p': 'Names, employee IDs, phone numbers, styles, contract numbers and secrets are replaced with codes before reaching the model and restored in the answer; IT maintains the company dictionary.',
      'sec.c8t': 'Tamper-evident audit log', 'sec.c8p': 'Every record is chained to the one before it, so changing, deleting or inserting any record shows up; verify integrity with one click.',
      'sec.c9t': 'Managed by department', 'sec.c9p': 'Skills, experts, connectors and security settings can be set for the whole plant, a department or a single PC — it’s always clear who can use what.',
      'cl.kicker': 'Changelog', 'cl.title': 'Continuously maintained and improved', 'cl.sub': 'The app updates itself to the latest version, and every update is recorded here.',
      'cl.d1': 'December 2026',
      'cl.d1k': 'Meeting notes upgrade: tells «me / remote» apart, live translation, minutes templates and chapters, playback, meeting reminders, Ctrl+Alt+R to start',
      'cl.d1j': 'Meeting notes: live transcription during meetings, AI writes the minutes and to-dos at the end; Chinese, Vietnamese and English',
      'cl.d1i': 'New "Image" entry on the home page and input box; read-aloud can use online voices (Alibaba Bailian) for a more natural sound',
      'cl.d1h': 'Skill market: browse by category, search, and install role-based skill suites in one click; edit images and batch-process them (resize, compress, watermark, collage)',
      'cl.d1g': 'Make images right in Agent mode: photos and mock-ups with AI image generation (Alibaba Bailian), posters, notices and charts laid out and rendered as images with exact text',
      'cl.d1a': 'IT can provide Python, Node.js and Git to every PC, so AI scripts no longer get stuck on "not installed"',
      'cl.d1b': 'Sensitive-data protection: company dictionary and detection rules, a heads-up before sending about what will be replaced, and personal protected terms',
      'cl.d1c': 'Tamper-evident audit log with one-click integrity check',
      'cl.d1d': 'Safer work in legacy apps: Esc stops at once, cursor position checked before typing',
      'cl.d1e': 'Share conversations: notifications, phone viewing, attachments, long images; answers can be read aloud',
      'cl.d1f': 'Background work such as compacting long chats and recaps can use a cheaper model',
      'cl.d2': 'November 2026',
      'cl.d2a': 'Code mode: write code like in VS Code, with project-wide search, Git and language services (go to definition, diagnostics)',
      'cl.d2b': 'Projects: turn folders into projects and pick up any time; attach read-only reference folders',
      'cl.d2c': 'The AI can work in legacy apps with no web version (ERP, WMS clients)',
      'cl.d2d': 'Team mode: several experts split the work, with a progress board',
      'cl.d2e': 'Scheduled reports run on an always-on PC, so they arrive even when employee PCs are off',
      'cl.d2f': 'One-step PC migration; fewer confirmations (AI-only folder, pre-approved scheduled tasks); video and audio preview',
      'cl.more': 'See the full changelog →',
    },
  }
  DICT.zh = { 'dl.version': '最新版本 {v} · {size} · {date} 发布', 'hero.downloadMac': '下载 Mac 版', 'hero.b1mac': 'Windows 10 / 11 · macOS 12+',
    'dl.subMac': 'Mac 上双击开通文件、按一下指纹就登录，不用填服务器地址。', 'dl.macVersion': 'Mac 版 {v}',
    'mob.version': '版本 {v} · {size}', 'mob.closed': '手机 App 暂未开放下载，请联系 IT 信息科技部。' }

  var TYPING = {
    zh: ['把 D:\\日报 里 9 月的日报按车间汇总成一张 Excel 表', '把这份通知翻译成越南语，排版成可以打印的 Word', '每周五下午生成质检周报，保存到 D:\\报表', '给供应商写一封英文邮件，询问 10 月面料交期'],
    vi: ['Tổng hợp nhật ký tháng 9 trong D:\\日报 theo xưởng thành một bảng Excel', 'Dịch thông báo này sang tiếng Việt và dàn trang Word để in', 'Mỗi chiều thứ Sáu tạo báo cáo QC tuần, lưu vào D:\\报表', 'Viết email tiếng Anh hỏi nhà cung cấp về hạn giao vải tháng 10'],
    en: ['Summarize September\u2019s daily reports in D:\\日报 by workshop into one Excel sheet', 'Translate this notice into Vietnamese as a printable Word file', 'Every Friday afternoon, generate the weekly QC report', 'Write an English email asking the supplier about October\u2019s fabric delivery'],
  }

  var HTML_LANG = { zh: 'zh-CN', vi: 'vi', en: 'en' }
  var lang = 'zh'
  var release = null

  function storage(key, value) {
    try {
      if (value === undefined) return localStorage.getItem(key)
      localStorage.setItem(key, value)
    } catch (e) { /* 隐私模式等存不了，没关系 */ }
    return null
  }

  // 中文原文从页面上记下来，切回中文时用
  var original = {}
  document.querySelectorAll('[data-i18n]').forEach(function (el) { original[el.getAttribute('data-i18n')] = el.textContent })
  document.querySelectorAll('[data-i18n-html]').forEach(function (el) { original[el.getAttribute('data-i18n-html')] = el.innerHTML })
  // 带 <kbd> 的说明也按 HTML 处理
  document.querySelectorAll('[data-i18n]').forEach(function (el) {
    if (el.querySelector('kbd')) original[el.getAttribute('data-i18n')] = el.innerHTML
  })

  function t(key) {
    var d = DICT[lang] || {}
    return d[key] != null ? d[key] : (DICT.zh[key] != null ? DICT.zh[key] : original[key])
  }

  function applyLang(next) {
    lang = DICT[next] || next === 'zh' ? next : 'zh'
    document.documentElement.lang = HTML_LANG[lang]
    document.querySelectorAll('[data-i18n]').forEach(function (el) {
      var key = el.getAttribute('data-i18n')
      var text = t(key)
      if (text == null) return
      if (/<kbd>/.test(text)) el.innerHTML = text
      else el.textContent = text
    })
    document.querySelectorAll('[data-i18n-html]').forEach(function (el) {
      var text = t(el.getAttribute('data-i18n-html'))
      if (text != null) el.innerHTML = text
    })
    document.querySelectorAll('.lang button').forEach(function (b) { b.classList.toggle('on', b.getAttribute('data-lang') === lang) })
    renderRelease()
    renderApp()
    restartTyping()
    storage('flyknit-landing-lang', lang)
  }

  document.querySelectorAll('.lang button').forEach(function (b) {
    b.addEventListener('click', function () { applyLang(b.getAttribute('data-lang')) })
  })

  // ---------- 导航 ----------
  var nav = document.querySelector('.nav')
  var menuBtn = document.querySelector('.menu-btn')
  function onScroll() { nav.classList.toggle('scrolled', window.scrollY > 8) }
  window.addEventListener('scroll', onScroll, { passive: true })
  onScroll()
  menuBtn.addEventListener('click', function () {
    var open = nav.classList.toggle('open')
    menuBtn.setAttribute('aria-expanded', String(open))
  })
  document.querySelectorAll('.nav-links a').forEach(function (a) {
    a.addEventListener('click', function () { nav.classList.remove('open'); menuBtn.setAttribute('aria-expanded', 'false') })
  })

  // ---------- 进场动画 ----------
  var reduce = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches
  var targets = document.querySelectorAll('.reveal, .tr-demo')
  if ('IntersectionObserver' in window && !reduce) {
    var io = new IntersectionObserver(function (entries) {
      entries.forEach(function (e) {
        if (!e.isIntersecting) return
        e.target.classList.add('in')
        e.target.querySelectorAll('.count').forEach(countUp)
        if (e.target.classList.contains('stat')) e.target.querySelectorAll('.count').forEach(countUp)
        io.unobserve(e.target)
      })
    }, { threshold: 0.15, rootMargin: '0px 0px -40px 0px' })
    targets.forEach(function (el) { io.observe(el) })
  } else {
    targets.forEach(function (el) { el.classList.add('in') })
  }

  function countUp(el) {
    if (el.dataset.done) return
    el.dataset.done = '1'
    var to = Number(el.getAttribute('data-to')) || 0
    var start = performance.now()
    var dur = 1200
    function step(now) {
      var p = Math.min(1, (now - start) / dur)
      el.textContent = String(Math.round(to * (1 - Math.pow(1 - p, 3))))
      if (p < 1) requestAnimationFrame(step)
    }
    requestAnimationFrame(step)
  }

  // ---------- 打字效果 ----------
  var typingEl = document.getElementById('typing')
  var typingTimer = null
  function restartTyping() {
    clearTimeout(typingTimer)
    var lines = TYPING[lang] || TYPING.zh
    if (reduce) { typingEl.textContent = lines[0]; return }
    var li = 0, ci = 0, deleting = false
    function tick() {
      var line = lines[li]
      if (!deleting) {
        ci++
        typingEl.textContent = line.slice(0, ci)
        if (ci >= line.length) { deleting = true; typingTimer = setTimeout(tick, 2200); return }
        typingTimer = setTimeout(tick, 55 + Math.random() * 45)
      } else {
        ci = Math.max(0, ci - 3)
        typingEl.textContent = line.slice(0, ci)
        if (ci === 0) { deleting = false; li = (li + 1) % lines.length; typingTimer = setTimeout(tick, 350); return }
        typingTimer = setTimeout(tick, 22)
      }
    }
    tick()
  }

  // ---------- 场景切换 ----------
  document.querySelectorAll('.tabs button').forEach(function (b) {
    b.addEventListener('click', function () {
      var name = b.getAttribute('data-tab')
      document.querySelectorAll('.tabs button').forEach(function (x) {
        x.classList.toggle('on', x === b)
        x.setAttribute('aria-selected', String(x === b))
      })
      document.querySelectorAll('.panel').forEach(function (p) { p.classList.toggle('on', p.getAttribute('data-panel') === name) })
    })
  })

  // ---------- 下载信息 ----------
  var exeBtn = document.getElementById('dl-exe')
  var zipBtn = document.getElementById('dl-zip')
  var meta = document.getElementById('dl-meta')
  var closed = document.getElementById('dl-closed')
  // Win7 / 8 / 8.1 的浏览器 UA 里是 Windows NT 6.x：装上也打不开（.NET 8、WebView2 都不支持），先说清楚。
  // 不藏下载按钮：IT 可能在老电脑上下载、拿到别的电脑上装
  document.getElementById('dl-oldos').hidden = !/Windows NT (5\.|6\.[0-3])/.test(navigator.userAgent)
  exeBtn.href = API + '/api/v1/public/download?format=exe'
  zipBtn.href = API + '/api/v1/public/download?format=zip'

  function size(bytes) {
    if (!bytes) return ''
    return bytes >= 1048576 ? (bytes / 1048576).toFixed(0) + ' MB' : Math.max(1, Math.round(bytes / 1024)) + ' KB'
  }

  // Mac 的浏览器：主按钮换成 Mac 版、步骤换成 Mac 的三步（iPad 的 Safari 也自称 Macintosh，靠触屏排除）
  var isMac = /Macintosh|Mac OS X/.test(navigator.userAgent) && !(navigator.maxTouchPoints > 1)
  var macBox = document.getElementById('dl-mac')
  var macMeta = document.getElementById('dl-mac-meta')
  var macBtns = { 'macos-arm64': document.getElementById('dl-mac-arm64'), 'macos-x64': document.getElementById('dl-mac-x64') }
  Object.keys(macBtns).forEach(function (p) { macBtns[p].href = API + '/api/v1/public/download?platform=' + p })

  function setKey(el, key) {
    el.setAttribute('data-i18n', key)
    var text = t(key)
    if (text != null) el.textContent = text
  }

  function renderMac(ok) {
    var mac = (ok && release.mac) || []
    var has = {}
    mac.forEach(function (m) { has[m.platform] = m })
    macBox.hidden = !mac.length
    Object.keys(macBtns).forEach(function (p) {
      macBtns[p].hidden = !has[p]
      // Mac 上打开时 Mac 按钮是主按钮
      macBtns[p].classList.toggle('primary', isMac)
      macBtns[p].classList.toggle('ghost', !isMac)
    })
    var versions = mac.map(function (m) { return m.version }).filter(function (v, i, a) { return a.indexOf(v) === i })
    macMeta.textContent = versions.length ? t('dl.macVersion').replace('{v}', versions.join(' / ')) : ''
    var macFirst = isMac && mac.length > 0
    document.getElementById('dl-steps-win').hidden = macFirst
    document.getElementById('dl-steps-mac').hidden = !macFirst
    document.getElementById('dl-req-mac').hidden = !mac.length
    setKey(document.getElementById('hero-b1'), mac.length ? 'hero.b1mac' : 'hero.b1')
    var hero = document.getElementById('hero-dl')
    hero.querySelector('use').setAttribute('href', macFirst ? '#i-apple' : '#i-windows')
    setKey(hero.querySelector('span'), macFirst ? 'hero.downloadMac' : 'hero.download')
    setKey(document.querySelector('.dl-sub'), macFirst ? 'dl.subMac' : 'dl.sub')
    // Mac 上把 Mac 那一块放到 Windows 按钮前面
    var actions = document.getElementById('dl-actions')
    if (macFirst && macBox.nextElementSibling !== actions) actions.parentNode.insertBefore(macBox, actions)
    if (macFirst) { exeBtn.classList.remove('primary'); exeBtn.classList.add('ghost') }
  }

  function renderRelease() {
    if (release === null) return
    var ok = release && release.download_enabled
    closed.hidden = !!ok
    meta.hidden = !ok
    var formats = (ok && release.formats) || []
    exeBtn.classList.toggle('disabled', formats.indexOf('exe') < 0)
    zipBtn.classList.toggle('disabled', formats.indexOf('zip') < 0)
    // 只有免安装版时，把它当主按钮
    zipBtn.classList.toggle('primary', formats.length === 1 && formats[0] === 'zip')
    zipBtn.classList.toggle('ghost', !(formats.length === 1 && formats[0] === 'zip'))
    exeBtn.hidden = ok && formats.indexOf('exe') < 0
    // 后台设了「只提供安装程序」时没有 zip：按钮直接不显示
    zipBtn.hidden = ok && formats.indexOf('zip') < 0
    if (ok) {
      var date = release.published_at ? new Date(release.published_at).toLocaleDateString(HTML_LANG[lang]) : ''
      meta.textContent = release.version ? t('dl.version').replace('{v}', release.version).replace('{size}', size(release.size)).replace('{date}', date) : ''
    }
    renderMac(ok)
  }

  fetch(API + '/api/v1/public/release', { cache: 'no-store' })
    .then(function (r) { return r.ok ? r.json() : { download_enabled: false } })
    .catch(function () { return { download_enabled: false } })
    .then(function (data) { release = data; renderRelease() })

  // ---------- 手机 App：扫码下载 ----------
  var appQr = document.getElementById('app-qr')
  var appMeta = document.getElementById('app-meta')
  var appLink = document.getElementById('app-link')
  var app = null

  function renderApp() {
    if (app === null) return
    var ok = app && app.available
    appLink.hidden = !ok
    appQr.classList.toggle('off', !ok)
    appMeta.classList.toggle('closed', !ok)
    appMeta.removeAttribute('data-i18n') // 不让切换语言时被换回「正在查询」
    appMeta.textContent = ok ? t('mob.version').replace('{v}', app.version_name).replace('{size}', size(app.size)) : t('mob.closed')
  }

  fetch(API + '/api/v1/public/mobile-app', { cache: 'no-store' })
    .then(function (r) { return r.ok ? r.json() : { available: false } })
    .catch(function () { return { available: false } })
    .then(function (data) {
      app = data
      if (app && app.available) {
        // 二维码里是完整地址：手机连公司 Wi-Fi 扫码直接下载
        var url = (API || window.location.origin) + app.download_path
        appLink.href = url
        if (typeof qrcode === 'function') {
          try {
            var qr = qrcode(0, 'M')
            qr.addData(url)
            qr.make()
            appQr.innerHTML = qr.createSvgTag({ cellSize: 4, margin: 0, scalable: true })
          } catch (e) { /* 地址太长之类：只留按钮 */ }
        }
      }
      renderApp()
    })

  document.getElementById('year').textContent = String(new Date().getFullYear())

  // ---------- 初始语言：上次选的 > 浏览器语言 > 中文 ----------
  var saved = storage('flyknit-landing-lang')
  var nav0 = (navigator.language || '').toLowerCase()
  applyLang(saved || (nav0.indexOf('vi') === 0 ? 'vi' : nav0.indexOf('en') === 0 ? 'en' : 'zh'))
})()
