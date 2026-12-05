import javax.swing.*;
import javax.swing.border.EmptyBorder;
import javax.swing.border.LineBorder;
import javax.swing.border.MatteBorder;
import javax.swing.filechooser.FileNameExtensionFilter;
import javax.swing.table.DefaultTableCellRenderer;
import javax.swing.table.DefaultTableModel;
import javax.swing.text.Style;
import javax.swing.text.StyleConstants;
import javax.swing.text.StyleContext;
import javax.swing.text.StyledDocument;
import java.awt.*;
import java.awt.event.WindowAdapter;
import java.awt.event.WindowEvent;
import java.io.File;
import java.nio.file.Files;
import java.nio.file.Path;
import java.nio.file.Paths;
import java.time.LocalTime;
import java.time.format.DateTimeFormatter;
import java.util.HashMap;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;

/** TeaTool Java 界面：深色扁平风，翻译逻辑复用 teatool.py。 */
public class TeaTool extends JFrame {
    private static final String[] PROVIDERS = {
            "DeepSeek", "通义千问", "Kimi", "腾讯元宝",
            "免费接口", "百度翻译", "有道翻译", "腾讯云翻译"
    };
    private static final Map<String, String[]> MODELS = new LinkedHashMap<>();
    private static final Map<String, String> DEFAULT_BASE = new HashMap<>();
    private static final Map<String, String> HINTS = new LinkedHashMap<>();
    private static final Set<String> FREE = Set.of("免费接口");
    private static final Set<String> OFFICIAL = Set.of("百度翻译", "有道翻译", "腾讯云翻译");

    static {
        MODELS.put("DeepSeek", new String[]{"deepseek-chat", "deepseek-reasoner"});
        MODELS.put("通义千问", new String[]{"qwen-plus", "qwen-max", "qwen-turbo", "qwen-long"});
        MODELS.put("Kimi", new String[]{
                "kimi-k2-turbo-preview", "kimi-k2-0905-preview",
                "moonshot-v1-128k", "moonshot-v1-32k", "moonshot-v1-8k"});
        MODELS.put("腾讯元宝", new String[]{"hy4-flash", "hy4", "hy3"});
        MODELS.put("免费接口", new String[]{
                "自动（全部引擎）", "MyMemory", "Google", "Lingva",
                "SimplyTranslate", "自定义接口"});
        MODELS.put("百度翻译", new String[]{"通用文本翻译"});
        MODELS.put("有道翻译", new String[]{"general"});
        MODELS.put("腾讯云翻译", new String[]{"TextTranslate"});

        DEFAULT_BASE.put("DeepSeek", "https://api.deepseek.com");
        DEFAULT_BASE.put("通义千问", "https://dashscope.aliyuncs.com/compatible-mode/v1");
        DEFAULT_BASE.put("Kimi", "https://api.moonshot.cn/v1");
        DEFAULT_BASE.put("腾讯元宝", "https://tokenhub.tencentmaas.com/v1");
        DEFAULT_BASE.put("免费接口", "");
        DEFAULT_BASE.put("百度翻译", "");
        DEFAULT_BASE.put("有道翻译", "");
        DEFAULT_BASE.put("腾讯云翻译", "");

        HINTS.put("DeepSeek", "OpenAI 兼容接口 · Key 仅保存在本机");
        HINTS.put("通义千问", "DashScope 兼容模式 · 模型名可手动输入");
        HINTS.put("Kimi", "Moonshot 开放平台 · 模型名可手动输入");
        HINTS.put("腾讯元宝", "TokenHub 接口 · 需先在控制台开通模型");
        HINTS.put("免费接口", "无需 API Key · 可配置自定义 URL 与响应字段");
        HINTS.put("百度翻译", "Key 格式：APPID:密钥（百度翻译开放平台）");
        HINTS.put("有道翻译", "Key 格式：应用ID:应用密钥（有道智云）");
        HINTS.put("腾讯云翻译", "Key 格式：SecretId:SecretKey（腾讯云机器翻译）");
    }

    private final Path appDir;
    private final Store store;

    private JTextField jarField;
    private JTextField outField;
    private JTextField glossaryField;
    private JTextField baseField;
    private JTextField customUrlField;
    private JTextField customFieldField;
    private JPasswordField keyField;
    private FlatCombo providerBox;
    private FlatCombo modelBox;
    private JSpinner batchSpinner;
    private JCheckBox rememberBox;
    private JCheckBox dictBox;
    private JPanel customPanel;

    private DefaultListModel<JarScan.Lang> langModel;
    private JList<JarScan.Lang> langList;
    private JLabel langCountLabel;
    private JLabel hintLabel;

    private StatCard todoCard;
    private StatCard cachedCard;
    private StatCard doneCard;
    private StatCard failCard;
    private FlatProgress progress;
    private JLabel progressLabel;
    private JLabel statusLabel;

    private JTextPane logPane;
    private StyledDocument logDoc;
    private DefaultTableModel previewModel;
    private JTable previewTable;

    private CardLayout cardLayout;
    private JPanel cards;
    private FlatButton logTab;
    private FlatButton previewTab;

    private FlatButton runButton;
    private FlatButton cancelButton;
    private FlatButton openButton;

    private Engine engine;
    private volatile boolean running;
    private JarScan.Result scanResult;
    private String lastProvider;
    private String lastOutput;
    private File lastDir;
    private String pythonLog = "";
    private final List<Object[]> pendingRows = new java.util.ArrayList<>();
    private final List<Runnable> pendingUi = new java.util.ArrayList<>();

    public TeaTool() {
        super("TeaTool · Minecraft 模组汉化工具");
        appDir = resolveAppDir();
        store = new Store(appDir.resolve("teatool_java.properties"));

        setDefaultCloseOperation(DO_NOTHING_ON_CLOSE);
        setSize(1180, 840);
        setMinimumSize(new Dimension(1020, 700));
        getContentPane().setBackground(Theme.BG);
        setLayout(new BorderLayout());

        add(buildHeader(), BorderLayout.NORTH);
        add(buildBody(), BorderLayout.CENTER);
        add(buildStatusBar(), BorderLayout.SOUTH);

        loadConfig();
        setRunning(false);
        startEventPump();
        addWindowListener(new WindowAdapter() {
            @Override public void windowClosing(WindowEvent e) {
                onClose();
            }
        });
        setLocationRelativeTo(null);
    }

    /** 后台线程只入队，由 EDT 统一刷新界面，避免跨线程修改 Swing 组件。 */
    private void startEventPump() {
        javax.swing.Timer pump = new javax.swing.Timer(120, e -> drainEvents());
        pump.start();
    }

    private void drainEvents() {
        List<Object[]> rows;
        List<Runnable> actions;
        synchronized (pendingRows) {
            rows = new java.util.ArrayList<>(pendingRows);
            pendingRows.clear();
            actions = new java.util.ArrayList<>(pendingUi);
            pendingUi.clear();
        }
        for (Runnable action : actions) {
            try {
                action.run();
            } catch (Exception ignored) {
                // 单条界面更新失败不影响整体
            }
        }
        if (!rows.isEmpty()) {
            java.util.Vector<Object> added = new java.util.Vector<>();
            for (Object[] row : rows) {
                if (previewModel.getRowCount() >= MAX_PREVIEW_ROWS) break;
                added.add(row);
            }
            if (!added.isEmpty()) {
                for (Object row : added) {
                    previewModel.addRow((Object[]) row);
                }
            }
        }
    }

    private static final int MAX_PREVIEW_ROWS = 5000;

    private static Path resolveAppDir() {
        try {
            Path self = Paths.get(TeaTool.class.getProtectionDomain()
                    .getCodeSource().getLocation().toURI());
            return Files.isDirectory(self) ? self : self.getParent();
        } catch (Exception ignored) {
            return Paths.get("").toAbsolutePath();
        }
    }

    // ---------------- 布局 ----------------

    private JComponent buildHeader() {
        JPanel header = new JPanel(new BorderLayout());
        header.setBackground(Theme.HEADER);
        header.setBorder(javax.swing.BorderFactory.createCompoundBorder(
                new MatteBorder(0, 0, 1, 0, Theme.BORDER),
                new EmptyBorder(16, 24, 14, 24)));

        JPanel titles = new JPanel(new GridLayout(2, 1));
        titles.setOpaque(false);
        titles.add(Theme.label("TeaTool", Theme.ACCENT, Theme.FONT_TITLE));
        titles.add(Theme.label("Minecraft 模组汉化工具 · Java 界面 + Python 核心",
                Theme.MUTED, Theme.FONT_SMALL));
        header.add(titles, BorderLayout.WEST);
        header.add(Theme.label("Java 21 · Swing", Theme.MUTED, Theme.FONT_SMALL),
                BorderLayout.EAST);
        return header;
    }

    private JComponent buildBody() {
        JPanel body = new JPanel(new BorderLayout(16, 0));
        body.setBackground(Theme.BG);
        body.setBorder(new EmptyBorder(16, 18, 12, 18));
        body.add(buildLeftColumn(), BorderLayout.WEST);
        body.add(buildRightColumn(), BorderLayout.CENTER);
        return body;
    }

    private JComponent buildLeftColumn() {
        JPanel left = new JPanel(new GridBagLayout());
        left.setOpaque(false);
        GridBagConstraints gc = new GridBagConstraints();
        gc.gridx = 0;
        gc.weightx = 1;
        gc.fill = GridBagConstraints.HORIZONTAL;
        gc.anchor = GridBagConstraints.NORTH;

        gc.gridy = 0;
        gc.insets = new Insets(0, 0, 14, 0);
        left.add(buildFileCard(), gc);
        gc.gridy = 1;
        left.add(buildApiCard(), gc);
        gc.gridy = 2;
        left.add(buildOutputCard(), gc);
        gc.gridy = 3;
        gc.weighty = 1;
        left.add(Box.createVerticalGlue(), gc);

        JScrollPane scroll = new JScrollPane(left);
        Theme.styleScroll(scroll);
        scroll.setBorder(null);
        scroll.setPreferredSize(new Dimension(450, 100));
        scroll.getViewport().setBackground(Theme.BG);
        return scroll;
    }

    private JComponent buildFileCard() {
        RoundPanel card = new RoundPanel(new BorderLayout(0, 10), 16);
        card.setBorder(new EmptyBorder(14, 16, 14, 16));
        card.add(cardTitle("① 文件与语言"), BorderLayout.NORTH);

        JPanel content = new JPanel();
        content.setOpaque(false);
        content.setLayout(new BoxLayout(content, BoxLayout.Y_AXIS));

        content.add(fieldLabel("Jar 文件"));
        content.add(Box.createVerticalStrut(5));
        jarField = new FlatField();
        JPanel jarLine = new JPanel(new BorderLayout(8, 0));
        jarLine.setOpaque(false);
        jarLine.add(jarField, BorderLayout.CENTER);
        jarLine.add(smallButton("浏览", e -> chooseJar()), BorderLayout.EAST);
        content.add(jarLine);
        content.add(Box.createVerticalStrut(10));

        langModel = new DefaultListModel<>();
        langList = new JList<>(langModel);
        langList.setBackground(Theme.CARD);
        langList.setForeground(Theme.TEXT);
        langList.setFont(Theme.FONT);
        langList.setSelectionBackground(Theme.ACCENT_DARK);
        langList.setSelectionForeground(Color.WHITE);
        langList.setFixedCellHeight(28);
        langList.setCellRenderer(new DefaultListCellRenderer() {
            @Override public Component getListCellRendererComponent(JList<?> list, Object value,
                    int index, boolean selected, boolean focus) {
                JLabel label = (JLabel) super.getListCellRendererComponent(
                        list, value, index, selected, focus);
                JarScan.Lang lang = (JarScan.Lang) value;
                label.setText((lang.nested() ? "[嵌套] " : "") + lang.path);
                label.setToolTipText(lang.path);
                label.setFont(Theme.FONT);
                label.setBorder(new EmptyBorder(4, 8, 4, 8));
                label.setBackground(selected ? Theme.ACCENT_DARK : Theme.CARD);
                label.setForeground(selected ? Color.WHITE : Theme.TEXT);
                return label;
            }
        });
        langList.addListSelectionListener(e -> {
            if (!e.getValueIsAdjusting()) updateLangCount();
        });

        JScrollPane listScroll = new JScrollPane(langList);
        Theme.styleScroll(listScroll);
        listScroll.setPreferredSize(new Dimension(100, 120));
        listScroll.setBorder(new LineBorder(Theme.BORDER, 1, true));
        listScroll.getViewport().setBackground(Theme.CARD);
        content.add(listScroll);
        content.add(Box.createVerticalStrut(6));

        JPanel tools = new JPanel(new FlowLayout(FlowLayout.LEFT, 0, 0));
        tools.setOpaque(false);
        tools.add(smallButton("全选英文", e -> selectEnglish()));
        tools.add(Box.createHorizontalStrut(8));
        tools.add(smallButton("全选", e -> selectAllLangs()));
        tools.add(Box.createHorizontalStrut(8));
        tools.add(smallButton("清空", e -> langList.clearSelection()));
        tools.add(Box.createHorizontalStrut(10));
        langCountLabel = Theme.label("尚未选择 jar", Theme.MUTED, Theme.FONT_SMALL);
        tools.add(langCountLabel);
        content.add(tools);

        card.add(content, BorderLayout.CENTER);
        return card;
    }

    private JComponent buildOutputCard() {
        RoundPanel card = new RoundPanel(new BorderLayout(0, 10), 16);
        card.setBorder(new EmptyBorder(14, 16, 14, 16));
        card.add(cardTitle("③ 输出与术语"), BorderLayout.NORTH);

        JPanel content = new JPanel();
        content.setOpaque(false);
        content.setLayout(new BoxLayout(content, BoxLayout.Y_AXIS));

        content.add(fieldLabel("输出目录"));
        content.add(Box.createVerticalStrut(5));
        outField = new FlatField();
        JPanel outLine = new JPanel(new BorderLayout(8, 0));
        outLine.setOpaque(false);
        outLine.add(outField, BorderLayout.CENTER);
        outLine.add(smallButton("浏览", e -> chooseOutDir()), BorderLayout.EAST);
        content.add(outLine);
        content.add(Box.createVerticalStrut(10));

        content.add(fieldLabel("术语表（可选，每行 英文=中文）"));
        content.add(Box.createVerticalStrut(5));
        glossaryField = new FlatField();
        JPanel glossaryLine = new JPanel(new BorderLayout(8, 0));
        glossaryLine.setOpaque(false);
        glossaryLine.add(glossaryField, BorderLayout.CENTER);
        glossaryLine.add(smallButton("浏览", e -> chooseGlossary()), BorderLayout.EAST);
        content.add(glossaryLine);
        content.add(Box.createVerticalStrut(10));

        JPanel batchLine = new JPanel(new BorderLayout(12, 0));
        batchLine.setOpaque(false);
        JPanel batchBox = new JPanel(new BorderLayout(0, 4));
        batchBox.setOpaque(false);
        batchBox.add(fieldLabel("批大小"), BorderLayout.NORTH);
        batchSpinner = new JSpinner(new SpinnerNumberModel(100, 1, 500, 10));
        batchSpinner.setFont(Theme.FONT);
        batchSpinner.setPreferredSize(new Dimension(110, 34));
        if (batchSpinner.getEditor() instanceof JSpinner.DefaultEditor) {
            JTextField editor = ((JSpinner.DefaultEditor) batchSpinner.getEditor()).getTextField();
            editor.setBackground(Theme.CARD_ALT);
            editor.setForeground(Theme.TEXT);
            editor.setCaretColor(Theme.ACCENT);
            editor.setFont(Theme.FONT);
            editor.setBorder(new EmptyBorder(4, 8, 4, 8));
        }
        batchBox.add(batchSpinner, BorderLayout.CENTER);
        batchLine.add(batchBox, BorderLayout.WEST);

        dictBox = new JCheckBox("使用 VMCT 词典（dict.vmct.top）");
        dictBox.setOpaque(false);
        dictBox.setForeground(Theme.TEXT);
        dictBox.setFont(Theme.FONT_SMALL);
        dictBox.setFocusPainted(false);
        batchLine.add(dictBox, BorderLayout.CENTER);
        content.add(batchLine);

        card.add(content, BorderLayout.CENTER);
        return card;
    }

    private JComponent buildApiCard() {
        RoundPanel card = new RoundPanel(new BorderLayout(0, 10), 16);
        card.setBorder(new EmptyBorder(14, 16, 14, 16));
        card.add(cardTitle("② 模型接口"), BorderLayout.NORTH);

        JPanel content = new JPanel();
        content.setOpaque(false);
        content.setLayout(new BoxLayout(content, BoxLayout.Y_AXIS));

        providerBox = new FlatCombo();
        providerBox.setModel(new DefaultComboBoxModel<>(PROVIDERS));
        modelBox = new FlatCombo();
        content.add(twoColumns(labeled("服务商", providerBox), labeled("模型", modelBox)));
        content.add(Box.createVerticalStrut(10));

        keyField = new FlatPasswordField();
        baseField = new FlatField();
        content.add(twoColumns(labeled("API Key", keyField), labeled("Base URL", baseField)));
        content.add(Box.createVerticalStrut(8));

        hintLabel = Theme.label("", Theme.MUTED, Theme.FONT_SMALL);
        hintLabel.setAlignmentX(Component.LEFT_ALIGNMENT);
        content.add(hintLabel);
        content.add(Box.createVerticalStrut(4));

        rememberBox = new JCheckBox("记住 Key（保存在本机配置）");
        rememberBox.setOpaque(false);
        rememberBox.setForeground(Theme.TEXT);
        rememberBox.setFont(Theme.FONT_SMALL);
        rememberBox.setFocusPainted(false);
        content.add(rememberBox);

        customPanel = new JPanel();
        customPanel.setOpaque(false);
        customPanel.setLayout(new BoxLayout(customPanel, BoxLayout.Y_AXIS));
        customPanel.setBorder(new EmptyBorder(8, 0, 0, 0));
        customPanel.add(fieldLabel("自定义接口 URL（用 {text} 表示原文）"));
        customPanel.add(Box.createVerticalStrut(5));
        customUrlField = new FlatField();
        customPanel.add(customUrlField);
        customPanel.add(Box.createVerticalStrut(8));
        customPanel.add(fieldLabel("响应字段（如 translation 或 data.0.text）"));
        customPanel.add(Box.createVerticalStrut(5));
        customFieldField = new FlatField();
        customPanel.add(customFieldField);
        customPanel.setVisible(false);
        content.add(customPanel);

        providerBox.addActionListener(e -> updateProvider());
        card.add(content, BorderLayout.CENTER);
        return card;
    }

    private JPanel labeled(String title, JComponent field) {
        JPanel panel = new JPanel(new BorderLayout(0, 4));
        panel.setOpaque(false);
        panel.add(Theme.label(title, Theme.MUTED, Theme.FONT_SMALL), BorderLayout.NORTH);
        panel.add(field, BorderLayout.CENTER);
        return panel;
    }

    private JPanel twoColumns(JComponent left, JComponent right) {
        JPanel row = new JPanel(new GridLayout(1, 2, 10, 0));
        row.setOpaque(false);
        row.add(left);
        row.add(right);
        row.setAlignmentX(Component.LEFT_ALIGNMENT);
        return row;
    }

    private JComponent buildRightColumn() {
        JPanel right = new JPanel(new BorderLayout(0, 12));
        right.setOpaque(false);

        JPanel stats = new JPanel(new GridLayout(1, 4, 12, 0));
        stats.setOpaque(false);
        todoCard = new StatCard("待翻译");
        cachedCard = new StatCard("缓存命中");
        doneCard = new StatCard("已翻译");
        failCard = new StatCard("失败");
        doneCard.setAccent(Theme.OK);
        failCard.setAccent(Theme.ERR);
        stats.add(todoCard);
        stats.add(cachedCard);
        stats.add(doneCard);
        stats.add(failCard);
        right.add(stats, BorderLayout.NORTH);

        right.add(buildLogArea(), BorderLayout.CENTER);
        right.add(buildRunBar(), BorderLayout.SOUTH);
        return right;
    }

    private JComponent buildLogArea() {
        RoundPanel card = new RoundPanel(new BorderLayout(), 16);
        card.setBorder(new EmptyBorder(12, 14, 12, 14));

        JPanel tabs = new JPanel(new FlowLayout(FlowLayout.LEFT, 8, 0));
        tabs.setOpaque(false);
        logTab = new FlatButton("运行日志", Theme.ACCENT_DARK);
        logTab.setFont(Theme.FONT_SMALL);
        logTab.setBorder(new EmptyBorder(6, 14, 6, 14));
        previewTab = new FlatButton("译文预览", Theme.CARD_ALT);
        previewTab.setFont(Theme.FONT_SMALL);
        previewTab.setBorder(new EmptyBorder(6, 14, 6, 14));
        logTab.addActionListener(e -> showCard("log"));
        previewTab.addActionListener(e -> showCard("preview"));
        tabs.add(logTab);
        tabs.add(previewTab);
        card.add(tabs, BorderLayout.NORTH);

        cardLayout = new CardLayout();
        cards = new JPanel(cardLayout);
        cards.setOpaque(false);
        cards.setBorder(new EmptyBorder(10, 0, 0, 0));

        logPane = new JTextPane();
        logPane.setEditable(false);
        logPane.setBackground(new Color(0x0C1526));
        logPane.setForeground(Theme.TEXT);
        logPane.setFont(Theme.MONO);
        logPane.setBorder(new EmptyBorder(10, 12, 10, 12));
        logDoc = logPane.getStyledDocument();
        initLogStyles();
        JScrollPane logScroll = new JScrollPane(logPane);
        Theme.styleScroll(logScroll);
        logScroll.setBorder(new LineBorder(Theme.BORDER, 1, true));
        logScroll.getViewport().setBackground(new Color(0x0C1526));
        cards.add(logScroll, "log");

        previewModel = new DefaultTableModel(
                new Object[]{"文件", "键", "原文", "译文", "状态"}, 0) {
            @Override public boolean isCellEditable(int row, int column) {
                return false;
            }
        };
        previewTable = new JTable(previewModel);
        stylePreviewTable();
        JScrollPane tableScroll = new JScrollPane(previewTable);
        Theme.styleScroll(tableScroll);
        tableScroll.setBorder(new LineBorder(Theme.BORDER, 1, true));
        tableScroll.getViewport().setBackground(Theme.CARD);
        cards.add(tableScroll, "preview");

        card.add(cards, BorderLayout.CENTER);
        cardLayout.show(cards, "log");
        return card;
    }

    private JComponent buildRunBar() {
        JPanel bar = new JPanel(new BorderLayout(14, 0));
        bar.setOpaque(false);

        JPanel progressBox = new JPanel(new BorderLayout(0, 6));
        progressBox.setOpaque(false);
        progressLabel = Theme.label("等待开始", Theme.MUTED, Theme.FONT_SMALL);
        progress = new FlatProgress();
        progressBox.add(progressLabel, BorderLayout.NORTH);
        progressBox.add(progress, BorderLayout.CENTER);
        bar.add(progressBox, BorderLayout.CENTER);

        JPanel buttons = new JPanel(new FlowLayout(FlowLayout.RIGHT, 8, 0));
        buttons.setOpaque(false);
        openButton = new FlatButton("打开输出目录", Theme.CARD_ALT);
        openButton.setFont(Theme.FONT_SMALL);
        openButton.addActionListener(e -> openOutputDir());
        cancelButton = new FlatButton("取消", new Color(0x334155));
        cancelButton.setFont(Theme.FONT_SMALL);
        cancelButton.addActionListener(e -> cancelRun());
        runButton = new FlatButton("开始汉化", Theme.ACCENT_DARK);
        runButton.setPreferredSize(new Dimension(132, 40));
        runButton.addActionListener(e -> startRun());
        buttons.add(openButton);
        buttons.add(cancelButton);
        buttons.add(runButton);
        bar.add(buttons, BorderLayout.EAST);
        return bar;
    }

    private JComponent buildStatusBar() {
        JPanel bar = new JPanel(new BorderLayout());
        bar.setBackground(Theme.HEADER);
        bar.setBorder(javax.swing.BorderFactory.createCompoundBorder(
                new MatteBorder(1, 0, 0, 0, Theme.BORDER),
                new EmptyBorder(6, 20, 6, 20)));
        statusLabel = Theme.label("就绪", Theme.MUTED, Theme.FONT_SMALL);
        bar.add(statusLabel, BorderLayout.WEST);
        bar.add(Theme.label("Python 核心 · Java Swing UI", Theme.MUTED, Theme.FONT_SMALL),
                BorderLayout.EAST);
        return bar;
    }

    private JLabel cardTitle(String text) {
        JLabel label = Theme.label(text, Theme.TEXT, Theme.FONT_H1);
        label.setBorder(new EmptyBorder(0, 0, 6, 0));
        return label;
    }

    private JLabel fieldLabel(String text) {
        JLabel label = Theme.label(text, Theme.MUTED, Theme.FONT_SMALL);
        label.setAlignmentX(Component.LEFT_ALIGNMENT);
        return label;
    }

    private FlatButton smallButton(String text, java.awt.event.ActionListener listener) {
        FlatButton button = new FlatButton(text, Theme.CARD_ALT);
        button.setFont(Theme.FONT_SMALL);
        button.setBorder(new EmptyBorder(7, 12, 7, 12));
        button.addActionListener(listener);
        return button;
    }

    private void stylePreviewTable() {
        previewTable.setBackground(Theme.CARD);
        previewTable.setForeground(Theme.TEXT);
        previewTable.setFont(Theme.FONT);
        previewTable.setRowHeight(28);
        previewTable.setShowGrid(false);
        previewTable.setIntercellSpacing(new Dimension(0, 0));
        previewTable.setSelectionBackground(Theme.SELECT);
        previewTable.setSelectionForeground(Color.WHITE);
        previewTable.setFillsViewportHeight(true);
        previewTable.setAutoResizeMode(JTable.AUTO_RESIZE_LAST_COLUMN);
        previewTable.getTableHeader().setBackground(Theme.HEADER);
        previewTable.getTableHeader().setForeground(Theme.MUTED);
        previewTable.getTableHeader().setFont(Theme.FONT_BOLD);
        previewTable.getTableHeader().setReorderingAllowed(false);
        previewTable.getTableHeader().setBorder(
                new MatteBorder(0, 0, 1, 0, Theme.BORDER));

        DefaultTableCellRenderer renderer = new DefaultTableCellRenderer() {
            @Override public Component getTableCellRendererComponent(JTable table, Object value,
                    boolean selected, boolean focus, int row, int column) {
                JLabel label = (JLabel) super.getTableCellRendererComponent(
                        table, value, selected, focus, row, column);
                label.setBorder(new EmptyBorder(0, 8, 0, 8));
                label.setFont(Theme.FONT);
                String flag = String.valueOf(table.getModel().getValueAt(row, 4));
                Color foreground = Theme.TEXT;
                if ("warn".equals(flag)) foreground = Theme.WARN;
                else if ("fail".equals(flag)) foreground = Theme.ERR;
                label.setForeground(selected ? Color.WHITE : foreground);
                label.setBackground(selected ? Theme.SELECT : Theme.CARD);
                return label;
            }
        };
        previewTable.setDefaultRenderer(Object.class, renderer);
        previewTable.getColumnModel().getColumn(0).setPreferredWidth(110);
        previewTable.getColumnModel().getColumn(1).setPreferredWidth(170);
        previewTable.getColumnModel().getColumn(2).setPreferredWidth(300);
        previewTable.getColumnModel().getColumn(3).setPreferredWidth(300);
        previewTable.getColumnModel().getColumn(4).setPreferredWidth(60);
    }

    private void initLogStyles() {
        Style base = StyleContext.getDefaultStyleContext().getStyle(StyleContext.DEFAULT_STYLE);
        StyleConstants.setFontFamily(base, Theme.MONO.getFamily());
        StyleConstants.setFontSize(base, 12);
        addLogStyle("info", Theme.TEXT, base);
        addLogStyle("ok", Theme.OK, base);
        addLogStyle("warn", Theme.WARN, base);
        addLogStyle("err", Theme.ERR, base);
    }

    private void addLogStyle(String name, Color color, Style parent) {
        Style style = logDoc.addStyle(name, parent);
        StyleConstants.setForeground(style, color);
    }

    private void showCard(String name) {
        cardLayout.show(cards, name);
        boolean logActive = "log".equals(name);
        logTab.setBase(logActive ? Theme.ACCENT_DARK : Theme.CARD_ALT);
        previewTab.setBase(logActive ? Theme.CARD_ALT : Theme.ACCENT_DARK);
        logTab.setForeground(logActive ? Color.WHITE : Theme.MUTED);
        previewTab.setForeground(logActive ? Theme.MUTED : Color.WHITE);
    }

    // ---------------- 配置 ----------------

    private void loadConfig() {
        String provider = store.get("provider", "DeepSeek");
        providerBox.setSelectedItem(provider);
        rememberBox.setSelected(store.getBool("remember", true));
        dictBox.setSelected(store.getBool("use_dict", true));
        batchSpinner.setValue(store.getInt("batch", 100));
        outField.setText(store.get("outdir", appDir.toString()));
        glossaryField.setText(store.get("glossary", ""));
        customUrlField.setText(store.get("free_url", ""));
        customFieldField.setText(store.get("free_field", "translation"));

        lastProvider = null;
        updateProvider();

        String jar = store.get("jar", "");
        jarField.setText(jar);
        if (!jar.isEmpty() && Files.exists(Paths.get(jar))) {
            scanJar(Paths.get(jar));
        }
        appendLog("info", "欢迎使用 TeaTool Java 版。选择 jar 后点击「开始汉化」。");
    }

    private void saveConfig() {
        stashCurrent();
        store.set("provider", String.valueOf(providerBox.getSelectedItem()));
        store.set("remember", String.valueOf(rememberBox.isSelected()));
        store.set("use_dict", String.valueOf(dictBox.isSelected()));
        store.set("batch", String.valueOf(batchSpinner.getValue()));
        store.set("jar", jarField.getText().trim());
        store.set("outdir", outField.getText().trim());
        store.set("glossary", glossaryField.getText().trim());
        store.set("free_url", customUrlField.getText().trim());
        store.set("free_field", customFieldField.getText().trim());
        if (!rememberBox.isSelected()) {
            for (String provider : PROVIDERS) {
                store.set("p." + provider + ".key", null);
            }
        }
        store.save();
    }

    private void stashCurrent() {
        if (lastProvider == null) return;
        String key = new String(keyField.getPassword()).trim();
        store.set("p." + lastProvider + ".key", rememberBox.isSelected() ? key : null);
        store.set("p." + lastProvider + ".base", baseField.getText().trim());
        Object model = modelBox.getSelectedItem();
        if (model != null) {
            store.set("p." + lastProvider + ".model", model.toString());
        }
    }

    private void updateProvider() {
        String provider = (String) providerBox.getSelectedItem();
        if (provider == null) return;
        stashCurrent();
        lastProvider = provider;

        boolean free = FREE.contains(provider);
        boolean official = OFFICIAL.contains(provider);
        modelBox.setModel(new DefaultComboBoxModel<>(MODELS.get(provider)));
        modelBox.setEditable(!free && !official);
        styleComboEditor();

        keyField.setEnabled(!free);
        baseField.setEnabled(!free && !official);
        hintLabel.setText(HINTS.get(provider));
        customPanel.setVisible(free);

        keyField.setText(store.get("p." + provider + ".key", ""));
        baseField.setText((free || official) ? ""
                : store.get("p." + provider + ".base", DEFAULT_BASE.get(provider)));
        String saved = store.get("p." + provider + ".model", MODELS.get(provider)[0]);
        modelBox.setSelectedItem(saved);
        if (modelBox.getSelectedIndex() < 0) {
            modelBox.setSelectedItem(MODELS.get(provider)[0]);
        }
        revalidate();
        repaint();
    }

    private void styleComboEditor() {
        if (!modelBox.isEditable()) return;
        Component editor = modelBox.getEditor().getEditorComponent();
        if (editor instanceof JTextField) {
            JTextField field = (JTextField) editor;
            field.setBackground(Theme.CARD_ALT);
            field.setForeground(Theme.TEXT);
            field.setCaretColor(Theme.ACCENT);
            field.setFont(Theme.FONT);
            field.setBorder(new EmptyBorder(6, 8, 6, 8));
        }
    }

    // ---------------- 文件选择 ----------------

    private void chooseJar() {
        JFileChooser chooser = new JFileChooser(lastDir);
        chooser.setDialogTitle("选择模组 jar");
        chooser.setFileFilter(new FileNameExtensionFilter("Jar 文件 (*.jar)", "jar"));
        if (chooser.showOpenDialog(this) == JFileChooser.APPROVE_OPTION) {
            File file = chooser.getSelectedFile();
            lastDir = file.getParentFile();
            jarField.setText(file.getAbsolutePath());
            if (outField.getText().trim().isEmpty()) {
                outField.setText(file.getParent());
            }
            scanJar(file.toPath());
        }
    }

    private void chooseOutDir() {
        JFileChooser chooser = new JFileChooser(lastDir);
        chooser.setDialogTitle("选择输出目录");
        chooser.setFileSelectionMode(JFileChooser.DIRECTORIES_ONLY);
        if (chooser.showOpenDialog(this) == JFileChooser.APPROVE_OPTION) {
            outField.setText(chooser.getSelectedFile().getAbsolutePath());
        }
    }

    private void chooseGlossary() {
        JFileChooser chooser = new JFileChooser(lastDir);
        chooser.setDialogTitle("选择术语表");
        chooser.setFileFilter(new FileNameExtensionFilter("文本文件 (*.txt, *.csv)", "txt", "csv"));
        if (chooser.showOpenDialog(this) == JFileChooser.APPROVE_OPTION) {
            glossaryField.setText(chooser.getSelectedFile().getAbsolutePath());
        }
    }

    private void scanJar(Path jar) {
        langCountLabel.setText("扫描中…");
        appendLog("info", "正在扫描：" + jar.getFileName());
        new SwingWorker<JarScan.Result, Void>() {
            @Override protected JarScan.Result doInBackground() throws Exception {
                return JarScan.scan(jar);
            }

            @Override protected void done() {
                try {
                    scanResult = get();
                    langModel.clear();
                    for (JarScan.Lang lang : scanResult.langs) {
                        langModel.addElement(lang);
                    }
                    selectEnglish();
                    if (scanResult.langs.isEmpty()) {
                        appendLog("warn", "未在 jar 中找到语言文件。");
                    } else {
                        appendLog("ok", "扫描完成：共 " + scanResult.langs.size()
                                + " 个语言文件（嵌套 " + scanResult.nestedCount + " 个）。");
                    }
                } catch (Exception exc) {
                    appendLog("err", "扫描失败：" + exc.getMessage());
                    langCountLabel.setText("扫描失败");
                }
            }
        }.execute();
    }

    private void selectAllLangs() {
        if (langModel.isEmpty()) {
            updateLangCount();
            return;
        }
        int[] all = new int[langModel.size()];
        for (int i = 0; i < all.length; i++) all[i] = i;
        langList.setSelectedIndices(all);
        updateLangCount();
    }

    private void selectEnglish() {
        if (langModel.isEmpty()) {
            updateLangCount();
            return;
        }
        int[] indexes = new int[langModel.size()];
        int count = 0;
        for (int i = 0; i < langModel.size(); i++) {
            if (langModel.get(i).english) indexes[count++] = i;
        }
        int[] selected = new int[count];
        System.arraycopy(indexes, 0, selected, 0, count);
        if (count == 0) {
            // 没有 en_us 时默认选中第一个非中文文件，避免无处下手
            selected = new int[]{0};
        }
        langList.setSelectedIndices(selected);
        updateLangCount();
    }

    private void updateLangCount() {
        int selected = langList.getSelectedIndices().length;
        if (langModel.isEmpty()) {
            langCountLabel.setText("未找到语言文件");
        } else {
            langCountLabel.setText("共 " + langModel.size() + " 个，已选 " + selected + " 个");
        }
    }

    // ---------------- 运行 ----------------

    private void startRun() {
        if (running) return;
        String jar = jarField.getText().trim();
        if (jar.isEmpty()) {
            warn("请先选择 jar 文件。");
            return;
        }
        if (!Files.exists(Paths.get(jar))) {
            warn("jar 文件不存在：" + jar);
            return;
        }
        List<JarScan.Lang> selected = langList.getSelectedValuesList();
        if (selected.isEmpty()) {
            warn("请至少选择一个语言文件。");
            return;
        }

        String provider = String.valueOf(providerBox.getSelectedItem());
        String key = new String(keyField.getPassword()).trim();
        String base = baseField.getText().trim();
        String model = String.valueOf(modelBox.getSelectedItem()).trim();
        boolean free = FREE.contains(provider);

        if (!free && key.isEmpty()) {
            warn("请填写 " + provider + " 的 API Key。");
            return;
        }
        Path outdir;
        try {
            outdir = Paths.get(outField.getText().trim().isEmpty()
                    ? appDir.toString() : outField.getText().trim());
            Files.createDirectories(outdir);
        } catch (Exception exc) {
            warn("无法创建输出目录：" + exc.getMessage());
            return;
        }

        String customUrl = customUrlField.getText().trim();
        String customField = customFieldField.getText().trim();
        if (free && "自定义接口".equals(model)
                && (!customUrl.contains("{text}") || customField.isEmpty())) {
            warn("自定义接口需要 URL 中包含 {text}，并填写响应字段。");
            return;
        }

        boolean removeSig = false;
        if (scanResult != null && scanResult.signed) {
            int result = JOptionPane.showConfirmDialog(this,
                    "检测到 META-INF 下的签名文件。\n修改后签名会失效，是否删除签名文件？",
                    "签名文件", JOptionPane.YES_NO_OPTION, JOptionPane.WARNING_MESSAGE);
            if (result != JOptionPane.YES_OPTION) return;
            removeSig = true;
        }

        saveConfig();

        Map<String, String> config = new LinkedHashMap<>();
        config.put("jar", jar);
        config.put("provider", provider);
        config.put("key", free ? "" : key);
        config.put("base", free ? "" : base);
        config.put("model", model);
        config.put("batch", String.valueOf(batchSpinner.getValue()));
        config.put("glossary", glossaryField.getText().trim());
        config.put("outdir", outdir.toString());
        config.put("remove_sig", removeSig ? "1" : "0");
        config.put("use_dict", dictBox.isSelected() ? "1" : "0");
        config.put("custom_url", customUrl);
        config.put("custom_field", customField.isEmpty() ? "translation" : customField);

        java.util.List<String> entries = new java.util.ArrayList<>();
        for (JarScan.Lang lang : selected) entries.add(lang.path);

        previewModel.setRowCount(0);
        logPane.setText("");
        todoCard.setValue(0);
        cachedCard.setValue(0);
        doneCard.setValue(0);
        failCard.setValue(0);
        progress.setProgress(0, 0);
        progressLabel.setText("准备中…");
        statusLabel.setText("启动 Python 核心…");
        lastOutput = null;
        openButton.setEnabled(false);
        setRunning(true);

        try {
            engine = new Engine();
            pythonLog = engine.start(config, entries, this::onEngineEvent);
            appendLog("info", "已启动：" + provider + " · " + model);
            appendLog("info", "核心命令：" + pythonLog);
        } catch (Exception exc) {
            setRunning(false);
            appendLog("err", "启动失败：" + exc.getMessage());
            JOptionPane.showMessageDialog(this, "无法启动 Python 核心：\n" + exc.getMessage(),
                    "启动失败", JOptionPane.ERROR_MESSAGE);
        }
    }

    private void onEngineEvent(String type, Map<String, String> data) {
        synchronized (pendingUi) {
            switch (type) {
                case "LOG":
                    pendingUi.add(() -> appendLogDirect(data.getOrDefault("level", "info"),
                            data.getOrDefault("msg", "")));
                    break;
                case "STATUS":
                    pendingUi.add(() -> statusLabel.setText(data.getOrDefault("msg", "")));
                    break;
                case "STATS":
                    pendingUi.add(() -> applyStats(data));
                    break;
                case "PROGRESS":
                    pendingUi.add(() -> applyProgress(data));
                    break;
                case "ROW":
                    synchronized (pendingRows) {
                        pendingRows.add(new Object[]{
                                data.getOrDefault("file", ""),
                                data.getOrDefault("key", ""),
                                data.getOrDefault("src", ""),
                                data.getOrDefault("dst", ""),
                                data.getOrDefault("flag", "ok")});
                    }
                    break;
                case "OUTPATH":
                    pendingUi.add(() -> lastOutput = data.get("path"));
                    break;
                case "DONE":
                    pendingUi.add(() -> finishRun("完成"));
                    break;
                case "FAIL":
                    pendingUi.add(() -> {
                        appendLogDirect("err", data.getOrDefault("msg", "未知错误"));
                        finishRun("出错");
                    });
                    break;
                default:
                    break;
            }
        }
    }

    private void applyStats(Map<String, String> data) {
        if (data.containsKey("todo")) todoCard.setValue(parseInt(data.get("todo")));
        if (data.containsKey("cached")) cachedCard.setValue(parseInt(data.get("cached")));
        if (data.containsKey("done")) doneCard.setValue(parseInt(data.get("done")));
        if (data.containsKey("fail")) failCard.setValue(parseInt(data.get("fail")));
    }

    private void applyProgress(Map<String, String> data) {
        int done = parseInt(data.get("done"));
        int total = parseInt(data.get("total"));
        progress.setProgress(done, total);
        int percent = total > 0 ? (int) Math.round(done * 100.0 / total) : 0;
        progressLabel.setText(done + " / " + total + "  （" + percent + "%）");
    }

    private static int parseInt(String value) {
        try {
            return Integer.parseInt(value);
        } catch (Exception ignored) {
            return 0;
        }
    }

    private void finishRun(String text) {
        if (!running) return;
        running = false;
        runButton.setEnabled(true);
        cancelButton.setEnabled(false);
        statusLabel.setText(text);
        if (lastOutput != null) {
            appendLog("ok", "输出文件：" + lastOutput);
            openButton.setEnabled(true);
        }
    }

    private void cancelRun() {
        if (!running) return;
        appendLog("warn", "已请求取消，等待核心结束当前批次…");
        statusLabel.setText("正在取消…");
        if (engine != null) engine.cancel();
        javax.swing.Timer timer = new javax.swing.Timer(400, null);
        timer.addActionListener(e -> {
            if (!running) {
                timer.stop();
                return;
            }
            if (engine == null || !engine.running()) {
                timer.stop();
                appendLog("warn", "已取消（已翻译的结果已写入缓存，下次可继续）。");
                finishRun("已取消");
            }
        });
        timer.setRepeats(true);
        timer.start();
    }

    private void setRunning(boolean value) {
        running = value;
        if (runButton != null) runButton.setEnabled(!value);
        if (cancelButton != null) cancelButton.setEnabled(value);
        if (openButton != null) openButton.setEnabled(!value && lastOutput != null);
        if (langList != null) langList.setEnabled(!value);
        if (providerBox != null) providerBox.setEnabled(!value);
    }

    private void openOutputDir() {
        try {
            Path path;
            if (lastOutput != null) {
                path = Paths.get(lastOutput).getParent();
            } else {
                String text = outField.getText().trim();
                path = text.isEmpty() ? appDir : Paths.get(text);
            }
            Desktop.getDesktop().open(path.toFile());
        } catch (Exception exc) {
            appendLog("err", "无法打开输出目录：" + exc.getMessage());
        }
    }

    private void appendLog(String level, String message) {
        synchronized (pendingUi) {
            pendingUi.add(() -> appendLogDirect(level, message));
        }
    }

    private void appendLogDirect(String level, String message) {
        try {
            String time = LocalTime.now().format(DateTimeFormatter.ofPattern("HH:mm:ss"));
            logDoc.insertString(logDoc.getLength(), "[" + time + "] " + message + "\n",
                    logDoc.getStyle(level == null ? "info" : level));
            if (logDoc.getLength() > 400_000) {
                logDoc.remove(0, logDoc.getLength() - 400_000);
            }
            logPane.setCaretPosition(logDoc.getLength());
        } catch (Exception ignored) {
            // 忽略日志插入异常
        }
    }

    private void warn(String message) {
        JOptionPane.showMessageDialog(this, message, "提示", JOptionPane.WARNING_MESSAGE);
    }

    private void onClose() {
        if (running) {
            int result = JOptionPane.showConfirmDialog(this,
                    "正在汉化，确定要退出吗？", "退出", JOptionPane.YES_NO_OPTION);
            if (result != JOptionPane.YES_OPTION) return;
            if (engine != null) engine.cancel();
        }
        saveConfig();
        dispose();
    }

    public static void main(String[] args) {
        if (args.length > 0 && "--smoke".equals(args[0])) {
            SwingUtilities.invokeLater(() -> {
                try {
                    TeaTool tool = new TeaTool();
                    tool.setVisible(true);
                    new javax.swing.Timer(1500, e -> {
                        tool.dispose();
                        System.out.println("SMOKE OK");
                        System.exit(0);
                    }).start();
                } catch (Throwable throwable) {
                    throwable.printStackTrace();
                    System.out.println("SMOKE FAIL");
                    System.exit(1);
                }
            });
            return;
        }
        SwingUtilities.invokeLater(() -> new TeaTool().setVisible(true));
    }
}
